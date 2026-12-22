using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;

namespace Deskbar.App;

// THE FOOT OF THE BAR'S TASK LIST IN THE INBOX LOOK (Deskbar task 740a2231; the owner, of the small "+1" / "All" button at
// the right end of the add row: he did not like where it was, and its name changed under him). In the Inbox look the row
// under the add box holds only what belongs to adding (the workspace chip, the flags, the play button), and the two
// buttons that used to share it move to a row of their own at the END of the list, as the approved mockup has it (`.b-ft`
// in notes\mockups\2026-11-26-tasks-redesign-round2): "All tasks" on the left, "Manager" on the right, two equal quiet
// buttons. The old look keeps its add row exactly as it was.
//
// WHAT THE OLD BUTTON SAID (PaintTaskMore, MoreText, ApplyMoreText), and what this one says instead:
//   nothing out of sight, panel wired     "All tasks", cut to "All" on a narrow bar   ->  "All tasks"
//   N lines out of sight                  "+N more", "+N waiting" or "+N more, W waiting", orange while some wait,
//                                         cut to "+N"                                  ->  "All tasks · N more"
//   the panel shown                       the same words on the picked fill; a click closes the panel
//                                                                                      ->  "Hide tasks"
//   no panel wired (expanded in place)    "+N more" / "Less"                           ->  "All tasks · N more" / "Fewer tasks"
// The count means what it always meant: the open lines out of sight in the list's viewer, scrolled away or below it
// (PaintTaskMore, LinesInSight), the lines folded into the "+N more waiting" line counted only while that line is out of
// sight too. A click does what it always did (OnTaskMoreClick: the panel shown or hidden, or the list expanded in place),
// and so does a right-click (nothing: the list's ContextMenuOpening is handled). The button shows when the old one would
// have; the Manager button when the App wired OpenManager, with the dot while Deskbar woke the manager and the user has
// not opened it since.
//
// OUTSIDE THE LINES' PANEL. The row is the last child of the list's own column, after the lines' viewer, never inside
// the panel the lines are drawn in: the slot count, the fold's place, the scroll and "+N more" all read that panel. The
// docked bar's fit (LineRoom) counts everything of the list's column but the viewer as what the list cannot give to
// lines, so it leaves the row its height. The manager's violet question line keeps its place above the lines.
public partial class FloatingBar
{
    Border? inboxFooter;
    Grid? inboxFooterButtons;
    Button? inboxAllTasks;
    Button? inboxManager;
    Button? inboxLastFiled;
    TextBlock? inboxAllTasksWords;
    System.Windows.Shapes.Ellipse? inboxManagerDot;
    TextBlock? inboxManagerWords;
    FrameworkElement? inboxManagerMark;

    // THE USAGE LINE (step 1 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md; task a5ec9e35, "Show current
    // usage limits"). One faint line at the top of the footer, above its buttons: the five-hour window on the left
    // ("5h 44% · 4h33m") and the week on the right ("week 7%"), the words UsageMeter.Line makes from the reading
    // state.json keeps, its tooltip saying both in full and when they were read. It shows only in the Inbox look, as the
    // footer does, and only once a reading exists, or once an attempt to read got none: then it is a faint "5h ?" whose
    // tooltip says why (UsageAttempts.MissingLine, Deskbar-reports #31). The App hands in UsageLine and calls RepaintUsage when its words may
    // have changed (a new reading, or a window's reset passing). Step 3 of the design adds "pace 3 of 5" to it.
    //
    // The five-hour figure ("5h 72%") is its own Run so it alone can be coloured: bold true yellow from 70% and bold red
    // from 85% (UsageLevel, task a80cf9fd, option A of its mockup). The yellow is NOT InboxLook.Amber, which means "needs
    // you" on the task lines; this one means "the window is filling". The reset time stays faint.
    //
    // The week figure ("week 78%") is a Run of its own on the right for the same reason, coloured by the same rule from
    // its own level (UsageLine.WeekLevel, task dc8d5422: "monitor and color weekly limits as we do with 5hour limits").
    // Once coloured, the week says how long until it resets (" · 2d4h", UsageLine.WeekRest), faint like the five-hour
    // countdown. The two figures are independent: a full week beside a quiet five-hour window is a calm "5h" and a red
    // "week".
    StackPanel? inboxFooterStack;
    Grid? inboxUsage;
    TextBlock? inboxUsageLeft;
    TextBlock? inboxUsageRight;
    System.Windows.Documents.Run? inboxUsageFigure;
    System.Windows.Documents.Run? inboxUsageRest;
    System.Windows.Documents.Run? inboxUsageWeekFigure;
    System.Windows.Documents.Run? inboxUsageWeekRest;

    /// <summary>The usage line's words (UsageMeter.Line), or none while there is no reading; left null, no line.</summary>
    internal Func<CSharpFunctionalExtensions.Maybe<Deskbar.Core.Tasks.UsageLine>>? UsageLine { get; init; }

    // A CLICK ON THE RED LOGIN LINE SIGNS IN (Deskbar task 69214298, "add /login without having to open the terminal").
    // While Claude Code's login is dead the line reads "Claude login expired · click to sign in" (ClaudeLogin.ExpiredLine,
    // UsageLine.SignIn), takes the hand cursor, and a click anywhere on it outside its own buttons runs SignInClaude: the
    // App's hidden `claude auth login` (ClaudeAccountSwitch.SignInAnother), whose browser finishes the sign-in. The
    // stepper's and the audit's buttons handle their own release, so it never reaches the line (see the line's handler).
    // Any other line ignores clicks, as before.
    bool usageSignsIn;

    // Whether the left button went down on the usage line itself, once (a single press, not the second of a double click):
    // only such a press's release signs in. Review of the branch: the shared click guard reads press counts only TaskButton
    // writes, so a double click on the line started two sign-ins, the second killing the first one's callback.
    bool usagePressed;

    /// <summary>Signs Claude Code in again with no terminal (ClaudeAccountSwitch.SignInAnother); left null, the red login line is not clickable.</summary>
    internal Action? SignInClaude { get; init; }

    /// <summary>For the tests: whether a click on the usage line signs in now.</summary>
    internal bool InboxUsageSignsIn => usageSignsIn;

    /// <summary>The usage line's words may have changed: the footer is painted again.</summary>
    internal void RepaintUsage() => PaintInboxFooterLook();

    // THE SESSION CAP ON THE USAGE LINE (task c7e0f4d4, option A of its mockup: "make this easily configurable from within
    // the bar"). Between the five-hour window and the week sits "3/8" (it read "sessions 3/8" until task d31fbcb1: the word
    // cost the five-hour words their countdown on a normal bar width, and the tooltip names it): the task sessions running now as the cap
    // counts them (ClaudeSessions.Slots) over the cap on running task sessions
    // (the setting AppState.ClaudeMaxSessions, never the usage pace under it, which the line says itself as "pace 3 of 8"; until now set only in Manage's "Run at most ... task sessions at once" box and by
    // `deskbar.cmd claude-max-sessions`). Two small round buttons after it, minus and plus, change the cap by one at once,
    // through the same WorkspaceManager.SetClaudeMaxSessions Manage's box calls, so there is no Apply and nothing half-typed.
    // The point is the moment the five-hour figure turns yellow: one click lowers the cap and queued resumes wait instead
    // of spending the window. Minus stops at 1, the least SetClaudeMaxSessions takes, and greys there. The count can read past the cap
    // (12/8): the user's own starts and comments are never held.
    //
    // It shows while the App hands in a count (SessionSlots: Claude task sessions on and a session list read), so the line
    // can show with the cap and no usage reading, the five-hour words then left empty. The stepper's clicks carry no click
    // guard (TaskClickIgnored): the footer does not move under the pointer, and a quick second click on plus is meant as
    // a second step, never as the tail of a double click.
    StackPanel? inboxCap;
    TextBlock? inboxCapWords;
    Button? inboxCapDown;
    Button? inboxCapUp;

    /// <summary>The task sessions running and the cap (ClaudeSessions.Slots), or none while there is no count; left null, no stepper.</summary>
    internal Func<CSharpFunctionalExtensions.Maybe<ClaudeSlots>>? SessionSlots { get; init; }

    /// <summary>Sets the cap on running task sessions (WorkspaceManager.SetClaudeMaxSessions); left null, the stepper's buttons do nothing.</summary>
    internal Func<int, CSharpFunctionalExtensions.Result>? SetSessionCap { get; init; }

    // What the stepper last painted, so a repaint on every session poll redraws the footer only when the numbers moved.
    CSharpFunctionalExtensions.Maybe<ClaudeSlots> paintedSlots;

    /// <summary>The running count or the cap may have changed (a session poll, a state change): the footer is painted
    /// again, but only when the numbers differ from what it shows.</summary>
    internal void RepaintSessionCap()
    {
        var slots = SessionSlots?.Invoke() ?? CSharpFunctionalExtensions.Maybe<ClaudeSlots>.None;
        if (!slots.Equals(paintedSlots)) PaintInboxFooterLook();
    }

    // A step of the stepper: the cap moved by one, never below 1, then the footer painted with the new number. A refusal
    // cannot come from a cap of 1 or more, but if one does it goes to the trace rather than a message box over the bar.
    void StepSessionCap(int by) =>
        (SessionSlots?.Invoke() ?? CSharpFunctionalExtensions.Maybe<ClaudeSlots>.None)
            .Map(slots => slots.Cap + by)
            .Bind(cap => cap >= 1 ? CSharpFunctionalExtensions.Maybe.From(cap) : CSharpFunctionalExtensions.Maybe<int>.None)
            .Tap(cap => SetSessionCap?.Invoke(cap)
                .TapError(error => ClickTrace.Write($"session cap step refused: {error}"))
                .Tap(PaintInboxFooterLook));

    // The stepper's round buttons: a quiet disc that lightens under the pointer, the footer buttons' colours.
    static readonly ControlTemplate InboxCapStepTemplate = Sealed((ControlTemplate)XamlReader.Parse(Theme.Xaml(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="Chrome" Background="{TemplateBinding Background}" CornerRadius="99">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Chrome" Property="Background" Value="#FF2C323D" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """)));

    Button CapStep(string name, string glyph, int by)
    {
        var button = TaskButton(name, new TextBlock { Text = glyph, Foreground = InboxLook.Ink, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center },
            () => StepSessionCap(by));
        button.Template = InboxCapStepTemplate;
        button.Background = InboxFooterFill;
        button.Margin = new Thickness(3, 0, 0, 0);
        return button;
    }

    // THE USAGE AUDIT'S BUTTON (UsageInvestigationActions.Audit.cs, docs/superpowers/specs/2026-12-07-usage-audit-design.md):
    // a round magnifier after the week on the usage line. A click audits the current five-hour window at once (its table lands
    // on a task in the Deskbar workspace, whose page opens); the right-click menu offers the window before and the Haiku
    // explainer of the last audit. It is the stepper's look (InboxCapStepTemplate), so the line keeps one kind of button. With
    // no AuditUsage wired (the tests' bars) it is not shown at all, so nothing offers a click that does nothing.
    Button AuditButton()
    {
        var button = TaskButton("Audit this usage window", InboxMarks.Icon("search", Math.Round(Text(8)), InboxLook.Ink),
            () => AuditUsage?.Invoke(""));
        button.Template = InboxCapStepTemplate;
        button.Background = InboxFooterFill;
        button.Margin = new Thickness(6, 0, 0, 0);
        button.ToolTip = "Audit this five-hour window: where its points went, Deskbar's own against yours, and what was avoidable.\n"
            + "Right-click for the previous window or a plain-words explanation.";
        // Init properties are set after the constructor that builds this row, so the check waits for the button to load.
        button.Visibility = Visibility.Collapsed;
        button.Loaded += (_, _) => button.Visibility = AuditUsage is null ? Visibility.Collapsed : Visibility.Visible;
        // The word each item hands AuditUsage: "" the current window, "previous" the one before, "explain" the last audit.
        MenuItem Item(string header, string word)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => AuditUsage?.Invoke(word);
            return item;
        }
        LazyMenu(button, menu =>
        {
            menu.Items.Add(Item("Audit this window", ""));
            menu.Items.Add(Item("Audit the previous window", "previous"));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Explain the last audit (Haiku)", "explain"));
        });
        return button;
    }

    // The stepper as the count says now; collapsed while there is none. Sizes follow the bar's text size like the usage words.
    void PaintSessionCap(CSharpFunctionalExtensions.Maybe<ClaudeSlots> slots)
    {
        paintedSlots = slots;
        if (inboxCap is null || inboxCapWords is null || inboxCapDown is null || inboxCapUp is null) return;
        inboxCap.Visibility = slots.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (slots.HasNoValue) return;
        var (running, cap) = (slots.Value.Running, slots.Value.Cap);
        inboxCapWords.FontSize = Text(8);
        // Started anyway counted apart (task 3206e543): "8/6 +6 anyway", not "14/6".
        inboxCapWords.Text = $"{slots.Value.Paced}/{cap}{slots.Value.AnywayWords}";
        var side = Math.Round(Text(8) * 1.6);
        new[] { inboxCapDown, inboxCapUp }.ToList().ForEach(b =>
        {
            b.Width = b.Height = side;
            ((TextBlock)b.Content).FontSize = Text(9);
        });
        // At a cap of 1 minus only LOOKS greyed: a disabled button passes its press on to the bar under it, so a quick
        // extra click on the way down would land on the bar as a press nobody claimed (review). Kept enabled, its click
        // reaches StepSessionCap, whose guard sets nothing below 1.
        inboxCapDown.Opacity = cap > 1 ? 1 : 0.4;
        inboxCap.ToolTip = $"{running} task {(running == 1 ? "session" : "sessions")} running; Deskbar runs at most {cap} at once and the rest wait their turn. "
                           + "Minus and plus change the most. While the usage pace shows on this line, Deskbar runs fewer than that for its own work. "
                           + "Your own starts and comments are never held, so the count can pass it." + slots.Value.AnywayTip;
    }

    /// <summary>For the tests: the stepper's words as shown ("3/8"), "" while it does not show.</summary>
    internal string InboxSessionCapWords =>
        inboxFooter is { Visibility: Visibility.Visible } && inboxUsage is { Visibility: Visibility.Visible } && inboxCap is { Visibility: Visibility.Visible }
            ? inboxCapWords?.Text ?? ""
            : "";

    /// <summary>For the tests: a click on the stepper's minus (-1) or plus (+1), as the button's own Click does.</summary>
    internal void ClickSessionCapStep(int by) =>
        (by < 0 ? inboxCapDown : inboxCapUp)?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>For the tests: whether the stepper's minus shows as usable (full ink) rather than greyed at a cap of 1.</summary>
    internal bool SessionCapDownUsable => inboxCapDown?.Opacity == 1;

    // What the last PaintTaskMore found: how many open lines are out of sight, and how many of those wait on the user.
    int inboxFooterHidden;
    int inboxFooterWaiting;

    internal const string InboxFooterTag = "task-list-footer";
    internal const string AllTasksName = "All tasks";
    internal const string LastFiledName = "Open the last filed task";

    // The task the last filed button opens now (InboxRecent.LastFiled over the board), or none without a board.
    Maybe<Deskbar.Core.Tasks.TaskItem> LastFiledTask() =>
        taskService is null ? Maybe<Deskbar.Core.Tasks.TaskItem>.None : Deskbar.Core.Tasks.InboxRecent.LastFiled(taskService.Board.Tasks);

    // A click on the last filed button: that task picked and opened, as a single click on its line does (OnTaskLineOpen).
    void OnLastFiledClick() =>
        LastFiledTask().Tap(task =>
        {
            selection.Select(task.Id);
            OpenTaskInWindow?.Invoke(task.Id);
        });

    // The footer's buttons: a rounded quiet fill that lightens under the pointer, their words centred (the mockup's
    // `.b-ft button`). Sealed, so the bar's threads in the tests may all use it.
    static readonly ControlTemplate InboxFooterButtonTemplate = Sealed((ControlTemplate)XamlReader.Parse(Theme.Xaml(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="Chrome" Background="{TemplateBinding Background}" CornerRadius="12" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Chrome" Property="Background" Value="#FF2C323D" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """)));

    static readonly Brush InboxFooterFill = Frozen(0xFF, 0x20, 0x24, 0x2C);
    static readonly Brush InboxFooterOnFill = Frozen(0xFF, 0x27, 0x2C, 0x36);
    static readonly Brush InboxFooterHairline = Frozen(0xFF, 0x2B, 0x2B, 0x30);

    // The row, built once with the list (BuildTaskList puts it after the lines' viewer); collapsed until a paint in the
    // Inbox look shows it.
    UIElement InboxFooterRow()
    {
        inboxAllTasksWords = new TextBlock { FontSize = Text(9), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        inboxAllTasks = FooterButton(AllTasksName, inboxAllTasksWords, OnTaskMoreClick);
        inboxManagerDot = new System.Windows.Shapes.Ellipse
        {
            Width = 6, Height = 6, Fill = InboxLook.Amber, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        var managerWords = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                inboxManagerDot,
                (inboxManagerMark = InboxMarks.Icon("spark", Math.Round(Text(9)), InboxLook.Violet)),
                (inboxManagerWords = new TextBlock { Text = "Manager", FontSize = Text(9), FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }),
            },
        };
        inboxManager = FooterButton("Manager", managerWords, () => OpenManager?.Invoke());
        Grid.SetColumn(inboxManager, 1);
        // THE LAST FILED BUTTON (Deskbar task 4755ed42, "add a button, near the bottom, that will open the last filed
        // task"): a small clock at the right end of the row, the Recent tab's icon, since it answers the same wish ("i
        // often want to open the task i just added", task 21476d41) in one click. A click opens the newest task he added
        // (InboxRecent.LastFiled, worked out at the click, so it is never a stale pick) the way a click on its line does
        // (OnLastFiledClick). Its tooltip names that task. It shows only while there is such a task and the App wired
        // OpenTaskInWindow (PaintInboxFooterLook), so it never offers a click that opens nothing.
        inboxLastFiled = FooterButton(LastFiledName, InboxMarks.Icon("recent", Math.Round(Text(9)), InboxLook.Ink), OnLastFiledClick);
        inboxLastFiled.HorizontalAlignment = HorizontalAlignment.Right;
        inboxLastFiled.Visibility = Visibility.Collapsed;
        Grid.SetColumn(inboxLastFiled, 2);
        var row = inboxFooterButtons = new Grid
        {
            // "All tasks" takes what Manager and the last filed button leave: on a narrow bar its count trims before they do.
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } },
            Children = { inboxAllTasks, inboxManager, inboxLastFiled },
        };
        // The usage line: the five-hour window takes what the week leaves, so on a narrow bar it trims first.
        inboxUsageFigure = new System.Windows.Documents.Run();
        inboxUsageRest = new System.Windows.Documents.Run();
        inboxUsageLeft = new TextBlock { FontSize = Text(8), Foreground = InboxLook.Ink3, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        inboxUsageLeft.Inlines.AddRange(new[] { inboxUsageFigure, inboxUsageRest });
        // The week: its figure and its countdown as two Runs, so the figure alone takes its level's ink.
        inboxUsageWeekFigure = new System.Windows.Documents.Run();
        inboxUsageWeekRest = new System.Windows.Documents.Run();
        inboxUsageRight = new TextBlock { FontSize = Text(8), Foreground = InboxLook.Ink3, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        inboxUsageRight.Inlines.AddRange(new[] { inboxUsageWeekFigure, inboxUsageWeekRest });
        Grid.SetColumn(inboxUsageRight, 2);
        // The session cap's stepper (THE SESSION CAP ON THE USAGE LINE above), between the five-hour words and the week.
        inboxCapWords = new TextBlock { FontSize = Text(8), Foreground = InboxLook.Ink2, VerticalAlignment = VerticalAlignment.Center };
        inboxCapDown = CapStep("Fewer sessions at once", "−", -1);
        inboxCapUp = CapStep("More sessions at once", "+", +1);
        inboxCap = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.Transparent, // the tooltip over the gaps between the words and the buttons too
            Children = { inboxCapWords, inboxCapDown, inboxCapUp },
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(inboxCap, "Claude sessions at once");
        Grid.SetColumn(inboxCap, 1);
        // The audit's button after the week (THE USAGE AUDIT'S BUTTON above).
        var audit = AuditButton();
        Grid.SetColumn(audit, 3);
        inboxUsage = new Grid
        {
            // The five-hour words take what the stepper and the week leave, so on a narrow bar they trim first.
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } },
            Children = { inboxUsageLeft, inboxCap, inboxUsageRight, audit },
            Margin = new Thickness(4, 0, 4, 5),
            Background = Brushes.Transparent, // so the tooltip shows over the gap between the two words too
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(inboxUsage, "Claude usage");
        // A click on the red login line signs in (A CLICK ON THE RED LOGIN LINE SIGNS IN above). MouseLeftButtonUp is not
        // raised here for a release a Button inside the line already handled (the stepper, the audit), so those keep
        // their own clicks; the click guard drops the tail of a double click and a release right after a repaint.
        inboxUsage.PreviewMouseLeftButtonDown += (_, e) => usagePressed = e.ClickCount == 1;
        inboxUsage.MouseLeftButtonUp += (_, e) =>
        {
            var pressed = usagePressed;
            usagePressed = false;
            if (!pressed || !usageSignsIn || SignInClaude is null || TaskClickIgnored()) return;
            e.Handled = true;
            SignInClaude();
        };
        // The line for the sessions this PC runs for another PC (FloatingBar.Hosted.cs, task ee0bf0c4) heads the footer.
        inboxFooterStack = new StackPanel { Children = { HostedFooterLine(), inboxUsage, row } };
        inboxFooter = new Border
        {
            Tag = InboxFooterTag,
            BorderBrush = InboxFooterHairline,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 6, 0, 0),
            Margin = new Thickness(0, 4, 0, 0),
            // The buttons join the row only while the Inbox look shows (PaintInboxFooterLook): in the old look the list has
            // no second "Manager" or panel button, so nothing that finds a button by its name finds two.
            Child = null,
            Visibility = Visibility.Collapsed,
        };
        return inboxFooter;
    }

    Button FooterButton(string name, UIElement content, Action press)
    {
        var button = TaskButton(name, content, press, ignoredWhen: TaskClickIgnored);
        button.Template = InboxFooterButtonTemplate;
        button.Background = InboxFooterFill;
        button.Padding = new Thickness(6, 4, 6, 4);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(0, 0, 0, 0);
        return button;
    }

    // PaintTaskMore's last word: the out-of-sight count it took, then the row as it should be now.
    void PaintInboxFooter(int hidden, int waiting)
    {
        inboxFooterHidden = hidden;
        inboxFooterWaiting = waiting;
        PaintInboxFooterLook();
    }

    // The row in the look on show: words, tooltips, which buttons show, and the panel's "on" state. Also called whenever
    // the panel opens or closes (PaintTaskMoreLook) and the manager's dot changes (PaintManagerDot).
    void PaintInboxFooterLook()
    {
        if (inboxFooter is null || inboxAllTasks is null || inboxManager is null || inboxAllTasksWords is null || inboxManagerDot is null) return;
        var allShown = inboxFooterHidden > 0 || taskListExpanded || ToggleTasksPanel is not null;
        var managerShown = OpenManager is not null;
        var lastFiled = OpenTaskInWindow is null ? Maybe<Deskbar.Core.Tasks.TaskItem>.None : LastFiledTask();
        var lastShown = lastFiled.HasValue;
        var usage = UsageLine?.Invoke() ?? CSharpFunctionalExtensions.Maybe<Deskbar.Core.Tasks.UsageLine>.None;
        var slots = SessionSlots?.Invoke() ?? CSharpFunctionalExtensions.Maybe<ClaudeSlots>.None;
        var hosted = PaintHosted();
        inboxFooter.Visibility = InboxBarOn && (allShown || managerShown || lastShown || usage.HasValue || slots.HasValue || hosted) ? Visibility.Visible : Visibility.Collapsed;
        inboxFooter.Child = InboxBarOn ? inboxFooterStack : null;
        PaintUsage(usage, slots);
        if (inboxFooterButtons is not null)
            inboxFooterButtons.Visibility = allShown || managerShown || lastShown ? Visibility.Visible : Visibility.Collapsed;
        // The add box and its row follow the same switch (FloatingBar.InboxAdd.cs); this paint runs on every list paint.
        PaintInboxAdd();
        inboxAllTasks.Visibility = allShown ? Visibility.Visible : Visibility.Collapsed;
        inboxManager.Visibility = managerShown ? Visibility.Visible : Visibility.Collapsed;
        // All tasks or Manager alone takes the first two columns; the last filed button keeps the third.
        Grid.SetColumnSpan(inboxAllTasks, managerShown ? 1 : 2);
        Grid.SetColumn(inboxManager, allShown ? 1 : 0);
        Grid.SetColumnSpan(inboxManager, allShown ? 1 : 2);
        inboxManager.Margin = new Thickness(allShown ? 3 : 0, 0, 0, 0);
        inboxAllTasks.Margin = new Thickness(0, 0, managerShown ? 3 : 0, 0);
        // The last filed button keeps its own small column at the right end; a gap before it only when a button is to its left.
        if (inboxLastFiled is not null)
        {
            inboxLastFiled.Visibility = lastShown ? Visibility.Visible : Visibility.Collapsed;
            inboxLastFiled.Margin = new Thickness(allShown || managerShown ? 3 : 0, 0, 0, 0);
            if (inboxLastFiled.Content is FrameworkElement clock) clock.Width = clock.Height = Math.Round(Text(9));
            inboxLastFiled.ToolTip = lastFiled.Map(task => $"Open the last task you filed: {task.Title}").GetValueOrDefault(LastFiledName);
        }

        // The bar's text size, which can change after the row was built (ApplyTaskListTextSize repaints the list).
        inboxAllTasksWords.FontSize = Text(9);
        if (inboxManagerWords is not null) inboxManagerWords.FontSize = Text(9);
        if (inboxManagerMark is not null) inboxManagerMark.Width = inboxManagerMark.Height = Math.Round(Text(9));

        var on = tasksPanelOn && ToggleTasksPanel is not null;
        var (words, more, tip) = AllTasksWords(on);
        inboxAllTasksWords.Inlines.Clear();
        inboxAllTasksWords.Inlines.Add(new Run(words) { Foreground = InboxLook.Ink, FontWeight = FontWeights.SemiBold });
        if (more.Length > 0) inboxAllTasksWords.Inlines.Add(new Run(more) { Foreground = InboxLook.Ink2 });
        inboxAllTasks.ToolTip = tip;
        inboxAllTasks.Background = on ? InboxFooterOnFill : InboxFooterFill;
        AutomationProperties.SetItemStatus(inboxAllTasks, on ? "on" : "off");

        var unread = ManagerUnread?.Invoke() == true;
        inboxManagerDot.Visibility = unread ? Visibility.Visible : Visibility.Collapsed;
        inboxManager.ToolTip = unread ? "The manager has news since you last opened it. " + ManagerTip : ManagerTip;
    }

    // The usage line as UsageLine says it now (see THE USAGE LINE above); collapsed while there is no reading. Its size
    // follows the bar's text size like the buttons' words.
    // Each figure (the five hours' and the week's) takes its own level's ink and weight; the rest of the line keeps the
    // TextBlocks' faint ink.
    // The session cap's stepper shares the line (THE SESSION CAP ON THE USAGE LINE), so the line shows while either has
    // something to say; with a count and no reading, the usage words are emptied and only the stepper shows.
    // The right TextBlock holds two Runs, so its own Text is never set: setting it would replace them with one plain Run.
    void PaintUsage(CSharpFunctionalExtensions.Maybe<Deskbar.Core.Tasks.UsageLine> usage, CSharpFunctionalExtensions.Maybe<ClaudeSlots> slots)
    {
        if (inboxUsage is null || inboxUsageLeft is null || inboxUsageRight is null || inboxUsageFigure is null || inboxUsageRest is null
            || inboxUsageWeekFigure is null || inboxUsageWeekRest is null) return;
        inboxUsage.Visibility = usage.HasValue || slots.HasValue ? Visibility.Visible : Visibility.Collapsed;
        PaintSessionCap(slots);
        usageSignsIn = usage.HasValue && usage.Value.SignIn && SignInClaude is not null;
        inboxUsage.Cursor = usageSignsIn ? System.Windows.Input.Cursors.Hand : null;
        if (usage.HasNoValue)
        {
            inboxUsageFigure.Text = inboxUsageRest.Text = inboxUsageWeekFigure.Text = inboxUsageWeekRest.Text = "";
            inboxUsage.ToolTip = null;
            return;
        }
        var line = usage.Value;
        inboxUsageLeft.FontSize = inboxUsageRight.FontSize = Text(8);
        PaintFigure(inboxUsageFigure, line.Figure, line.Level);
        inboxUsageRest.Text = line.Rest;
        PaintFigure(inboxUsageWeekFigure, line.WeekFigure, line.WeekLevel);
        inboxUsageWeekRest.Text = line.WeekRest;
        inboxUsage.ToolTip = line.Tip;
    }

    // One figure's words in its level's ink, bold unless calm (THE USAGE LINE above).
    static void PaintFigure(System.Windows.Documents.Run figure, string words, Deskbar.Core.Tasks.UsageLevel level)
    {
        figure.Text = words;
        figure.Foreground = UsageInk(level);
        figure.FontWeight = level == Deskbar.Core.Tasks.UsageLevel.Calm ? FontWeights.Normal : FontWeights.Bold;
    }

    // A figure's ink for its level (see THE USAGE LINE above).
    static Brush UsageInk(Deskbar.Core.Tasks.UsageLevel level) => level switch
    {
        Deskbar.Core.Tasks.UsageLevel.Near => InboxLook.UsageRed,
        Deskbar.Core.Tasks.UsageLevel.High => InboxLook.UsageYellow,
        _ => InboxLook.Ink3,
    };

    /// <summary>For the tests: the five-hour figure's words, ink and weight as painted.</summary>
    internal (string Words, Brush? Ink, FontWeight Weight) InboxUsageFigure => Painted(inboxUsageFigure);

    /// <summary>For the tests: the week figure's words, ink and weight as painted.</summary>
    internal (string Words, Brush? Ink, FontWeight Weight) InboxUsageWeekFigure => Painted(inboxUsageWeekFigure);

    static (string Words, Brush? Ink, FontWeight Weight) Painted(System.Windows.Documents.Run? figure) =>
        (figure?.Text ?? "", figure?.Foreground, figure?.FontWeight ?? FontWeights.Normal);

    /// <summary>For the tests: the usage line's words as shown ("5h 44% · 4h33m | week 7%"), "" while it does not show.</summary>
    internal string InboxUsageWords =>
        inboxFooter is { Visibility: Visibility.Visible } && inboxUsage is { Visibility: Visibility.Visible }
            ? $"{inboxUsageFigure?.Text}{inboxUsageRest?.Text} | {inboxUsageWeekFigure?.Text}{inboxUsageWeekRest?.Text}"
            : "";

    // The panel button's words, its quieter count, and its one-sentence tooltip (see the header).
    (string Words, string More, string Tip) AllTasksWords(bool panelShown)
    {
        var hidden = inboxFooterHidden;
        var more = hidden > 0 ? $" · {hidden} more" : "";
        var outOfSight = hidden == 0 ? ""
            : inboxFooterWaiting > 0 ? $"; {hidden} more {(hidden == 1 ? "is" : "are")} out of sight here, {inboxFooterWaiting} of them waiting on you"
            : $"; {hidden} more {(hidden == 1 ? "is" : "are")} out of sight here";
        return panelShown ? ("Hide tasks", "", "Close the tasks panel.")
            : ToggleTasksPanel is not null ? (AllTasksName, more, $"Open the tasks panel with every task, open and closed{outOfSight}.")
            : taskListExpanded ? ("Fewer tasks", "", "Show only the first lines again.")
            : (AllTasksName, more, $"Show every task in this list{outOfSight}.");
    }

    /// <summary>For the tests: the footer's panel button's words as shown ("All tasks · 3 more"), "" while it does not show.</summary>
    internal string InboxFooterWords =>
        inboxFooter is { Visibility: Visibility.Visible } && inboxAllTasks is { Visibility: Visibility.Visible } && inboxAllTasksWords is not null
            ? string.Concat(inboxAllTasksWords.Inlines.OfType<Run>().Select(r => r.Text))
            : "";

    /// <summary>For the tests: whether the footer row shows.</summary>
    internal bool InboxFooterShown => inboxFooter is { Visibility: Visibility.Visible };
}
