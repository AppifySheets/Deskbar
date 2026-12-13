using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE SESSIONS THIS PC RUNS FOR ANOTHER PC, IN ITS OWN TASKS PANEL (Deskbar task ee0bf0c4; mockup
// https://claude.ai/artifact/SKH4evjdkdVKHEetG9RoEu, Petre's picks "1-b; 2-ok"). On a PC that is also a session server
// (IT-PC094 runs DESKTOP-EUMPUNP's sessions) the person at it sees, after their own lines in the Inbox's Claude and All
// tabs, a section captioned "RUNNING FOR DESKTOP-EUMPUNP 2" and one row per hosted session: its mark (a filled dot while
// it works, a ring while idle, faint once ended), the task's title and, under it, the status line or the client's open
// question and the repo; the memory of claude and every process it started on the right.
//
// READ-ONLY. The client owns each task: no menu, no drag, no close, no comment, and the rows are not keys of the list
// (Keys), so the arrow keys and F2 never land on one. A click unfolds the row in place into its page: status line, session,
// repo, worktree, memory, and two buttons, Open Claude (a terminal attached to the session HERE, `claude attach`, through
// ClaudeTaskActions.AttachTo) and Open folder. A second click folds it.
//
// The data is RemoteHosting's view (HostedView), which TasksBoard puts on the TasksView as Hosted; the bar's summary line
// (FloatingBar.Hosted.cs) opens the panel here through TasksBoard.ShowHosted -> ShowHostedSection.
public partial class TasksWindow
{
    internal const string HostedCaptionId = "inbox-hosted";
    internal const string HostedRowTag = "hosted-row";
    // The buttons' automation names, apart from the task lines' own "Open Claude", so nothing that finds one by name finds the other.
    internal const string HostedOpenClaudeName = "Open Claude on this hosted session";
    internal const string HostedOpenFolderName = "Open this hosted session's folder";

    /// <summary>Opens a terminal attached to a hosted session on this PC (the App: ClaudeTaskActions.AttachTo). Null hides the button.</summary>
    internal Action<HostedLine, string>? OpenHostedClaude { get; set; }

    /// <summary>Opens a hosted session's worktree in File Explorer. Null hides the button.</summary>
    internal Action<string>? OpenHostedFolder { get; set; }

    // The hosted rows unfolded into their page, by the client's task id. Kept while the panel is open; a row that leaves
    // the view leaves its entry behind harmlessly (the set is tiny).
    readonly HashSet<Guid> hostedOpen = [];

    /// <summary>For the tests: the hosted rows drawn, by task id, in order.</summary>
    internal IReadOnlyList<Guid> HostedRowsShown { get; private set; } = [];

    // THE HOSTED FILTER (Deskbar task 9f4dc9a5, Petre on IT-PC094: "give me a separate filter for this at the top in the
    // remote pc"). The section sits after every line of the person's own, so on a server with a long list of its own it
    // was a scroll away. A chip in the header's workspace row, beside the machine chips ("For DESKTOP-EUMPUNP 2",
    // HostedChipButton), lists only the hosted sessions while it is on: the person's own lines are not drawn, whatever
    // the tab, and the section is drawn on any tab. A second click, a tab picked (ChooseInboxTab), a machine chip
    // (PickMachine) or the window following one of his own lines (a note added, a task opened from the bar, a terminal in
    // front: TasksWindow.InboxLine.cs, TasksWindow.InboxPage.cs) turns it off. Window state only, like the tab: it is not kept across a restart, and a PC that hosts
    // nothing shows no chip and so never has it on (HostedOnlyNow).
    bool hostedOnly;

    // The filter in force for this view: on, something to show, and the tabs in force. A search (the tabs do not apply,
    // !Tabbed) searches his own tasks, so the filter steps aside while it is typed and is back once it is cleared. With
    // nothing hosted any more the chip is gone, so DrawInbox turns the flag off (ForgetHostedOnly): his own lines come
    // back, and a session hosted hours later does not hide them again with no click from him.
    bool HostedOnlyNow(TasksView view) => hostedOnly && view.Hosted is { Lines.Count: > 0 } && view.Inbox is { Tabbed: true };

    // Called at each Inbox draw: the flag goes off once nothing is hosted (see HostedOnlyNow).
    void ForgetHostedOnly(TasksView view)
    {
        if (view.Hosted is not { Lines.Count: > 0 }) hostedOnly = false;
    }

    /// <summary>For the tests: whether the hosted filter lists only the hosted sessions now.</summary>
    internal bool HostedOnlyShown => latest is { } view && HostedOnlyNow(view);

    /// <summary>The automation name of the hosted filter's chip (Deskbar task 9f4dc9a5), for the tests.</summary>
    internal static string HostedChipName(string client) => $"Sessions running for {client}";

    // The hosted filter's chip (see hostedOnly), drawn as a machine chip is (MachineChipButton): outlined, filled while
    // on, the client's name and how many of its sessions are live.
    Button HostedChipButton(HostedView hosted, bool on)
    {
        var count = hosted.Live.Count;
        var button = InboxButton(Row(Text($"For {hosted.ClientName}", 12, on ? InboxLook.Ink : InboxLook.Ink2),
                Text(count.ToString(), 12, InboxLook.Ink, FontWeights.SemiBold, new Thickness(5, 0, 0, 0))),
            HostedChipName(hosted.ClientName), () =>
            {
                hostedOnly = !on;
                RedrawInbox();
            }, new Thickness(8, 3, 8, 3), on ? InboxLook.Raised : Brushes.Transparent, 9, InboxLook.StrongLine);
        button.Margin = new Thickness(6, 2, 0, 2);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = on
            ? $"Showing only the sessions this PC runs for {hosted.ClientName}. Click to show your own tasks too."
            : $"{count} {(count == 1 ? "session runs" : "sessions run")} here for {hosted.ClientName}. Click to list only those.";
        AutomationProperties.SetItemStatus(button, on ? "checked" : "unchecked");
        return button;
    }

    // Whether the section belongs in the tab on show: it is Claude's work, so the Claude and All tabs, and the one list
    // shown while the tabs do not apply (a search). Under the hosted filter it is all there is, so on every tab.
    bool HostedInTab(TasksView view, InboxView inbox) => HostedOnlyNow(view) || !inbox.Tabbed || inboxTab is InboxTab.Claude or InboxTab.All;

    // What the section adds to the redraw signature (InboxSignature): every field a row draws, and which rows are open, so
    // a new status line, a memory sample or a click redraws, and nothing else does.
    string HostedSignature(TasksView view) =>
        view.Hosted is not { } hosted ? ""
        : $"|hosted|{hosted.Client}|{hostedOnly}|{string.Join(',', hostedOpen.Order())}|"
          + string.Join(',', hosted.Lines.Select(l => $"{l.TaskId}{l.Title}{l.StatusLine}{l.State}{l.Busy}{l.ShortId}{l.Folder}{l.Repo}{l.MemoryBytes}{l.Problem}"));

    /// <summary>
    /// The bar's summary line was clicked (TasksBoard.ShowHosted): the Claude tab, any task page closed, and the section
    /// scrolled to the top of the list once it is drawn.
    /// </summary>
    internal void ShowHostedSection()
    {
        if (latest?.Inbox is null) return;
        while (inboxPage is not null) BackFromPage();
        if (InboxPage.Visibility == Visibility.Visible) LeaveInboxPage();
        inboxRevealPending = null;
        ChooseInboxTab(InboxTab.Claude);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var caption = Rows.Children.OfType<FrameworkElement>().FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == HostedCaptionId);
            if (caption is not null) Scroller.ScrollToVerticalOffset(Math.Max(0, caption.TranslatePoint(new Point(0, 0), Rows).Y));
        });
    }

    // The section after the owner's lines (DrawInbox calls it last). Nothing at all when this PC hosts nothing.
    void DrawHosted(TasksView view, InboxView inbox)
    {
        HostedRowsShown = [];
        if (view.Hosted is not { Lines.Count: > 0 } hosted || !HostedInTab(view, inbox)) return;
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, Rows.Children.Count > 0 ? 16 : 10, 10, 5), Tag = "task-group" };
        AutomationProperties.SetAutomationId(caption, HostedCaptionId);
        caption.Children.Add(Text($"RUNNING FOR {hosted.ClientName.ToUpperInvariant()}", 11, InboxLook.Ink3, FontWeights.SemiBold));
        caption.Children.Add(Text($"{hosted.Live.Count}", 11, InboxLook.Ink2, FontWeights.SemiBold, new Thickness(7, 0, 0, 0)));
        caption.Children.Add(Text("read-only, the other PC owns these tasks", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(7, 0, 0, 0)));
        Rows.Children.Add(caption);
        hosted.Lines.ToList().ForEach(line => Rows.Children.Add(HostedRow(line, hosted.ClientName)));
        HostedRowsShown = hosted.Lines.Select(l => l.TaskId).ToList();
    }

    // One hosted session: the row, and under it its page while unfolded.
    UIElement HostedRow(HostedLine line, string client)
    {
        var ended = line.State is HostedState.Ended or HostedState.Refused;
        var open = hostedOpen.Contains(line.TaskId);

        var title = Text(line.Title, 13, ended ? InboxLook.Ink3 : InboxLook.Ink2);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var under = string.Join(" · ", new[] { Said(line), line.Repo ?? "" }.Where(s => s.Length > 0));
        var words = new StackPanel { Children = { title } };
        if (under.Length > 0)
        {
            var second = Text(under, 11.5, InboxLook.Ink3);
            second.TextTrimming = TextTrimming.CharacterEllipsis;
            words.Children.Add(second);
        }
        var memory = Text(line.MemoryBytes is { } bytes ? HostedViews.Gb(bytes) : ended ? "" : "…", 12, InboxLook.Ink3, margin: new Thickness(10, 0, 0, 0));
        memory.ToolTip = "Memory of claude and every process it started on this PC";
        var grid = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
        };
        var mark = Mark(line);
        Grid.SetColumn(words, 1);
        Grid.SetColumn(memory, 2);
        grid.Children.Add(mark);
        grid.Children.Add(words);
        grid.Children.Add(memory);

        var row = new Border
        {
            Tag = HostedRowTag,
            Child = grid,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(4, 0, 4, 1),
            CornerRadius = new CornerRadius(8),
            Background = open ? InboxLook.Raised : Brushes.Transparent,
            Cursor = Cursors.Hand,
            Opacity = ended ? 0.6 : 1,
            ToolTip = open ? "Fold" : "Show this session",
        };
        AutomationProperties.SetName(row, $"{line.Title}, for {client}");
        row.MouseEnter += (_, _) => { if (!hostedOpen.Contains(line.TaskId)) row.Background = InboxLook.Surface; };
        row.MouseLeave += (_, _) => { if (!hostedOpen.Contains(line.TaskId)) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!hostedOpen.Remove(line.TaskId)) hostedOpen.Add(line.TaskId);
            RedrawInbox();
        };
        return open ? new StackPanel { Tag = HostedRowTag, Children = { row, HostedPage(line, client) } } : row;
    }

    // The words after the title: the client's open question or status line, else what the record says (starting, refused
    // with its reason, ended).
    // A session waiting on a question at its start (Deskbar task d077ef48, HostedBook.WaitingProblem) says that first: the
    // client's line still reads "Starting on …", and the answer can only be given here, through Open Claude.
    static string Said(HostedLine line) =>
        line.Running && HostedBook.Waits(line.Problem) ? "waits on a question at its start: unfold it and use Open Claude to answer"
        : line.StatusLine.Length > 0 && line.State is not HostedState.Refused ? line.StatusLine
        : line.State switch
        {
            HostedState.Starting => "starting",
            HostedState.Refused => $"not started: {line.Problem}",
            HostedState.Ended => $"ended {line.Since.ToLocalTime():HH:mm}",
            _ => line.Busy ? "working" : "idle",
        };

    // A filled dot while the session works, a ring while it idles or starts, a faint ring once it is over.
    static FrameworkElement Mark(HostedLine line) => new System.Windows.Shapes.Ellipse
    {
        Width = 10,
        Height = 10,
        Margin = new Thickness(0, 4, 9, 0),
        VerticalAlignment = VerticalAlignment.Top,
        Fill = line.Running && line.Busy ? InboxLook.Blue : Brushes.Transparent,
        Stroke = line.Running ? InboxLook.Blue : InboxLook.Ink3,
        StrokeThickness = 1.6,
        ToolTip = line.Running ? (line.Busy ? "Working" : "Idle") : line.State,
    };

    // The row's page, unfolded under it: what the server knows, and the two buttons. Nothing editable.
    UIElement HostedPage(HostedLine line, string client)
    {
        var facts = new Grid { Margin = new Thickness(29, 2, 10, 4) };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        facts.ColumnDefinitions.Add(new ColumnDefinition());
        var pairs = new (string Name, string Value)[]
        {
            ("For", client),
            ("Status line", line.StatusLine),
            ("Session", line.ShortId is { Length: > 0 } sid ? $"{sid} · {(line.Running ? line.Busy ? "working" : "idle" : line.State)} since {line.Since.ToLocalTime():HH:mm}" : line.State),
            ("Repo", line.Repo ?? ""),
            ("Worktree", line.Folder),
            ("Memory", line.MemoryBytes is { } bytes ? $"{HostedViews.Gb(bytes)}, claude and the processes it started" : ""),
            ("Problem", line.Problem ?? ""),
        }.Where(p => p.Value.Length > 0).ToList();
        pairs.Select((p, i) => (p, i)).ToList().ForEach(x =>
        {
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // Top-aligned on the value's first line (a TextBox keeps a pixel or two of its own padding above its text).
            var name = Text(x.p.Name, 12, InboxLook.Ink3, margin: new Thickness(0, 2, 12, 1));
            name.VerticalAlignment = VerticalAlignment.Top;
            var value = new TextBox
            {
                // Selectable, so a path or an id can be copied, and read-only: nothing here changes the task.
                Text = x.p.Value, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                Foreground = InboxLook.Ink2, FontSize = 12, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0), Margin = new Thickness(0, 1, 0, 1),
            };
            Grid.SetRow(name, x.i);
            Grid.SetRow(value, x.i);
            Grid.SetColumn(value, 1);
            facts.Children.Add(name);
            facts.Children.Add(value);
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(29, 2, 10, 8) };
        if (OpenHostedClaude is not null && line.CanAttach)
            buttons.Children.Add(HostedButton("Open Claude", HostedOpenClaudeName, $"A terminal attached to session {line.ShortId} on this PC", () => OpenHostedClaude?.Invoke(line, client)));
        if (OpenHostedFolder is not null && line.Folder.Length > 0)
            buttons.Children.Add(HostedButton("Open folder", HostedOpenFolderName, line.Folder, () => OpenHostedFolder?.Invoke(line.Folder)));
        var note = Text($"Comments, the thread and every change stay on {client}.", 11.5, InboxLook.Ink3, margin: new Thickness(29, 0, 10, 8));
        return new StackPanel { Children = { facts, buttons, note } };
    }

    static Button HostedButton(string words, string name, string tip, Action press)
    {
        var button = new Button
        {
            Content = Text(words, 12, InboxLook.Ink, FontWeights.SemiBold),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 6, 0),
            Background = InboxLook.RaisedHot,
            BorderThickness = new Thickness(0),
            ToolTip = tip,
            Cursor = Cursors.Hand,
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, e) =>
        {
            e.Handled = true;
            press();
        };
        return button;
    }
}
