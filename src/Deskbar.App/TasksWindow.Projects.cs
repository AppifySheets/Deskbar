using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A PROJECT'S LINE IN THE INBOX (step 1 of the project assistant design, approved on 2026-12-16; Core's InboxProjects has
// the rules, TaskProjects the model). Petre: "i want to manage my attention better". Under "Everywhere" each project's
// tasks are folded under one line at the top of the Inbox, right under the pinned lines. The line is drawn in the place a
// bar group's caption would be (TasksWindow.GroupOfFor answers a workspace's project first), so the folding, the sticky
// copy and the keys work as they do for a group. What it adds, top to bottom:
//   * the head, a click folds or opens the project in every tab (TasksBoard.FoldWorkspace, AppState.InboxOpenProjects):
//     a chevron and the name (how many lines the project has in this tab is in the tooltip), then one KIND CHIP per kind
//     that waits on him, drawn as the bar's kind pills are (FloatingBar.KindButtons.cs: the Inbox's own mark, the count
//     in the mark's ink, the words). A press on a chip lists every task of that kind under the head, a second press goes
//     back to the do-next list (Deskbar task e72c3610, option A of docs/superpowers/mockups/2026-12-16-project-lines.html);
//   * the do-next list: the first tasks that wait on him, in the Inbox's section order, each a click away from its page
//     (step 2's assistant writes this list; until then Core's fallback picks it). Each item is the line's own mark, the
//     title, under it what the task says now (its question while it waits, else its status line: TaskRowView.Detail), and
//     how long it has waited, brighter once over a day (InboxProjects.IsOld). While the project is folded a last
//     "N more waiting" opens it;
//   * the actions row, always there so the row does not jump around: the assistant's actions (step 2) and Close finished
//     (Deskbar task d1e06aa0), with an Undo beside it while what it closed can still come back. Step 1's Merge
//     commands button became the user's merge-commands skill on 2026-12-16 (Core's MergeCommands says why).
public partial class TasksWindow
{
    UIElement ProjectCaption(TasksView view, InboxProjectSummary project, InboxGroupRun run, bool folded, bool afterAnother)
    {
        var body = new StackPanel();
        body.Children.Add(ProjectHead(view, project, run, folded));
        // What the project's assistant says (step 2): its question (amber, it waits on him) or its answer to read; a click
        // opens its page, where he answers or reads the rest.
        if (project.AssistantSays.HasValue) body.Children.Add(AssistantSays(project));
        var rows = view.Groups.SelectMany(g => g.Rows).DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        // A pressed kind whose count fell to 0 is forgotten, so its chip does not come back pressed when a task of that
        // kind turns up later (review finding).
        if (pressedKinds.TryGetValue(project.Project, out var kept) && project.CountOf(kept) == 0) pressedKinds.Remove(project.Project);
        var pressed = PressedKind(project);
        // A pressed chip lists every task of its kind (InboxProjects.Shown). With none pressed: the assistant's own list
        // when it wrote one today (step 2, `task project-next`), else the one Core picks.
        if (pressed.HasNoValue && project.Next.HasValue) body.Children.Add(AssistantNext(project.Next.Value));
        else
        {
            var shown = InboxProjects.Shown(project, pressed).Where(l => rows.ContainsKey(l.Id)).ToList();
            shown.ForEach(line => body.Children.Add(DoNextItem(line, rows[line.Id])));
            // What the list leaves out, while the tasks themselves are folded out of sight: a click opens the project. Only
            // lines that opening it would show count: this tab's, drawn in the project's blocks (a pinned line has no
            // Group and stays above every project), not already listed (review finding: the summary counts every tab).
            var listed = shown.Select(l => l.Id).ToHashSet();
            var more = project.WaitingLines.Count(l => l.Tab == inboxTab && l.Group is not null && !listed.Contains(l.Id));
            if (pressed.HasNoValue && folded && more > 0) body.Children.Add(MoreWaiting(project, more));
        }
        body.Children.Add(ProjectActions(view, project));
        return new Border
        {
            BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(0, afterAnother ? 1 : 0, 0, 0),
            Margin = new Thickness(4, afterAnother ? 6 : 4, 10, 0), Padding = new Thickness(0, afterAnother ? 5 : 0, 0, 2),
            Child = body, Tag = "task-group",
        };
    }

    // The head: the fold button (chevron and name; a click folds or opens the project, the same path as a group's caption,
    // TasksBoard.FoldWorkspace) with the kind chips docked on its right, outside it, so a press on a chip does not fold.
    // The name is in the project's colour (ProjectInk).
    UIElement ProjectHead(TasksView view, InboxProjectSummary project, InboxGroupRun run, bool folded)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Border { Child = InboxMarks.Icon(folded ? "chevR" : "chevD", 10, InboxLook.Ink3), Width = 14, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(Text(project.Name, 13, ProjectInk(view, project.Project) ?? InboxLook.Ink, FontWeights.Bold));
        if (project.Waiting == 0) head.Children.Add(Text("nothing waits on you", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(12, 0, 0, 0)));
        var button = InboxButton(head, project.Name, () => FoldProject(project.Project, folded),
            new Thickness(0, 2, 6, 2), Brushes.Transparent, 5);
        // Folds on the press, not the release (TasksWindow.PressFold.cs, task 9e256388).
        PressToFold(button);
        // At the left edge and stretched, as the group's caption (GroupCaption).
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Tag = "task-group";
        // The lines the project has in this tab used to stand beside the name; the chips now say what waits, so the
        // bare number moved here (the mockup's "the count next to the name should be what waits").
        var lines = run.Count == 1 ? "1 line" : $"{run.Count} lines";
        button.ToolTip = folded ? $"Show {project.Name}'s tasks ({lines} in this tab)" : $"Fold {project.Name}'s tasks behind this line, in every tab ({lines} in this tab)";
        AutomationProperties.SetItemStatus(button, folded ? "collapsed" : "expanded");
        AutomationProperties.SetAutomationId(button, $"inbox-project-{project.Project}");
        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        // The red mains first (Deskbar task f4561130): the one thing on the line that blocks every merge of the project.
        project.RedMains.ToList().ForEach(red => chips.Children.Add(RedMainChip(project, red)));
        new[] { WaitKind.Answer, WaitKind.Merge, WaitKind.Deploy }.Where(k => project.CountOf(k) > 0).ToList()
            .ForEach(kind => chips.Children.Add(KindChip(project, kind)));
        var dock = new DockPanel { LastChildFill = true, Tag = "task-group" };
        DockPanel.SetDock(chips, Dock.Right);
        dock.Children.Add(chips);
        dock.Children.Add(button);
        return dock;
    }

    // THE PROJECT'S COLOUR, for its name on its line and on its quiet line while it sleeps. A project is one of the bar's
    // groups (TaskProjects.FromGroups), so this is the group's colour on the bar, the one GroupCaption and the rails use:
    // folded, a project has no rail beside it, and the name alone says which band of the bar it is. Null for a group set to
    // "no colour", or one with no member on show: the caller keeps its plain ink. A recolour redraws the Inbox, since the
    // redraw signature holds every place's colour.
    static Brush? ProjectInk(TasksView view, Guid project) =>
        GroupPlace(view, project).Map(p => p.Colour).GetValueOrDefault(null) is { } own ? Theme.Ink(own) : null;

    // THE PRESSED KIND CHIP of each project (Deskbar task e72c3610). Kept for the window's life only: a filter for a
    // glance, not a setting, so a restart opens every project on its do-next list again.
    readonly Dictionary<Guid, WaitKind> pressedKinds = [];

    Maybe<WaitKind> PressedKind(InboxProjectSummary project) =>
        pressedKinds.TryGetValue(project.Project, out var kind) && project.CountOf(kind) > 0 ? kind : Maybe<WaitKind>.None;

    // One kind chip: the Inbox's mark for the kind, the count in the mark's ink and the words, as the bar's kind pill. A
    // press lists only that kind under the head; a press on the pressed chip clears it. Pressed, it wears the amber edge.
    Button KindChip(InboxProjectSummary project, WaitKind kind)
    {
        var count = project.CountOf(kind);
        var mark = kind switch { WaitKind.Merge => InboxMark.ReadyToMerge, WaitKind.Deploy => InboxMark.WaitsForDeploy, _ => InboxMark.Asks };
        var words = kind switch { WaitKind.Merge => "to merge", WaitKind.Deploy => "to deploy", _ => count == 1 ? "question" : "questions" };
        var pressed = PressedKind(project) is { HasValue: true } now && now.Value == kind;
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new Border { Child = InboxMarks.Icon(InboxMarks.IconOf(mark), 11, InboxMarks.InkOf(mark)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        content.Children.Add(Text($"{count}", 11.5, InboxMarks.InkOf(mark), FontWeights.SemiBold));
        content.Children.Add(Text($" {words}", 11.5, InboxLook.Ink2));
        var chip = InboxButton(content, $"{project.Name}: {count} {words}", () => PressKind(project.Project, kind),
            new Thickness(7, 1, 8, 1), pressed ? InboxLook.RaisedHot : InboxLook.Raised, 9, pressed ? InboxLook.Amber : null);
        chip.Margin = new Thickness(5, 0, 0, 0);
        chip.Tag = "task-group";
        chip.ToolTip = pressed ? $"Back to {project.Name}'s do-next list" : $"List only {project.Name}'s tasks waiting {(kind == WaitKind.Answer ? "for your answer" : words)}";
        AutomationProperties.SetItemStatus(chip, pressed ? "pressed" : "");
        AutomationProperties.SetAutomationId(chip, $"inbox-project-{project.Project}-{kind}");
        return chip;
    }

    // THE RED MAIN CHIP (Deskbar task f4561130, "show red main somewhere clear"; Core's InboxProjects.RedMainsOf picks which).
    // Drawn louder than the kind chips on purpose: a dark red fill with a red edge, the warning mark and the words in the
    // usage-limit red, "main red" (the branch's own name when it is not main). With several red mains, or one in a
    // repository that is not the project's own, the chip names the repository too (ProjectRedMain.Words). A press opens
    // the red run on GitHub, the way a link in the owning task's text opens (TasksBoard.OpenLink: that task's workspace first). The tooltip says since when, which
    // checks failed, and who owns the fix, or that nobody does yet.
    static readonly Brush RedMainFill = Frozen(0xFF, 0x3A, 0x16, 0x1A);

    Button RedMainChip(InboxProjectSummary project, ProjectRedMain red)
    {
        var repo = red.Repository.Split('/').Last();
        var words = red.Words(alone: project.RedMains.Count == 1);
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(Text("⚠ ", 11.5, InboxLook.UsageRed, FontWeights.Bold));
        content.Children.Add(Text(words, 11.5, InboxLook.UsageRed, FontWeights.SemiBold));
        var run = Uri.TryCreate(red.Red.Url, UriKind.Absolute, out var uri) ? uri : null;
        var chip = InboxButton(content, $"{project.Name}: {red.Repository} {words}",
            () => { if (run is not null) Actions?.OpenLink?.Invoke(red.Anchor, run); },
            new Thickness(7, 1, 8, 1), RedMainFill, 9, InboxLook.UsageRed);
        chip.Margin = new Thickness(5, 0, 0, 0);
        chip.Tag = "task-group";
        var since = red.Red.At.ToLocalTime().ToString("d MMM, HH:mm");
        var checks = red.Red.Checks.Count > 0 ? $"\nFailing: {string.Join(", ", red.Red.Checks)}" : "";
        var owner = red.OwnerTitle.HasValue ? $"\nFix owned by: {red.OwnerTitle.Value}" : "\nNo task owns the fix yet";
        chip.ToolTip = $"{red.Repository}'s {red.Red.Branch} is red since {since}{checks}{owner}"
            + (run is not null ? "\nClick to open the red run on GitHub" : "");
        AutomationProperties.SetAutomationId(chip, $"inbox-project-{project.Project}-redmain-{repo}");
        return chip;
    }

    void PressKind(Guid project, WaitKind kind)
    {
        if (pressedKinds.TryGetValue(project, out var now) && now == kind) pressedKinds.Remove(project);
        else pressedKinds[project] = kind;
        RedrawInbox();
    }

    // "N more waiting" under a folded project's list: a click opens the project, where every task is on its line.
    Button MoreWaiting(InboxProjectSummary project, int more)
    {
        var button = InboxButton(Text($"{more} more waiting", 11.5, InboxLook.Blue), $"{project.Name}: {more} more waiting",
            () => FoldProject(project.Project, folded: true), new Thickness(4, 0, 6, 1), Brushes.Transparent, 5);
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.Margin = new Thickness(36, 0, 0, 0);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Tag = "task-group";
        button.ToolTip = $"Open {project.Name}: every task under its line";
        return button;
    }

    // A click on a project's head, or on With others' caption (FoldingSectionCaption, its key in the project's place). Open only for the draw (the page of one of its tasks is open, FoldedNow), it is not saved
    // open, so folding it means leaving that page (review finding: the click did nothing before).
    void FoldProject(Guid project, bool folded)
    {
        if (!folded && latest is { } view && view.FoldedWorkspaces.Contains(project))
        {
            LeaveInboxPage();
            RedrawInbox();
            return;
        }
        Actions?.FoldWorkspace?.Invoke(project, !folded);
    }

    // One do-next item, a click opens its page as a click on its line does (OpenInboxPage): the line's own mark (the same
    // glyph and ink as on its Inbox line, so the kind reads without the old "Answer" word), the title, under it what the
    // task says now (its question while it waits, else its status line), and how long it has waited, on the right. The age
    // is the line's (InboxLine.Since), refreshed once a minute with the lines' own (projectTimes), and drawn in full ink,
    // semibold, once it is over a day (InboxProjects.IsOld): brighter, not a new colour, since every colour of the Inbox
    // already says something (rose is other people, red the usage limit).
    Button DoNextItem(InboxLine line, TaskRowView row)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mark = new Border { Child = InboxMarks.Icon(InboxMarks.IconOf(line.Mark), 12, InboxMarks.InkOf(line.Mark)), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = row.Title, FontSize = 12, Foreground = InboxLook.Ink, TextTrimming = TextTrimming.CharacterEllipsis });
        var says = ManagerSession.OneLine(row.Detail, 200);
        if (says.Length > 0) words.Children.Add(new TextBlock { Text = says, FontSize = 11, Foreground = InboxLook.Ink3, TextTrimming = TextTrimming.CharacterEllipsis });
        var now = Now();
        var old = InboxProjects.IsOld(line.Since, now);
        var age = Text(TaskAge.Format(now - line.Since), 11, old ? InboxLook.Ink : InboxLook.Ink3, old ? FontWeights.SemiBold : FontWeights.Normal, new Thickness(8, 1, 0, 0));
        age.VerticalAlignment = VerticalAlignment.Top;
        age.ToolTip = $"Waiting since {line.Since.ToLocalTime():d MMM, HH:mm}";
        projectTimes.Add((age, line.Since));
        Grid.SetColumn(words, 1);
        Grid.SetColumn(age, 2);
        grid.Children.Add(mark);
        grid.Children.Add(words);
        grid.Children.Add(age);
        var button = InboxButton(grid, says.Length > 0 ? $"{row.Title}: {says}" : row.Title, () => OpenInboxPage(line.Id), new Thickness(4, 1, 6, 2), Brushes.Transparent, 5);
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(14, 0, 0, 0);
        button.Tag = "task-group";
        button.ToolTip = says.Length > 0 ? $"{row.Title}\n{row.Detail}" : $"Open \"{row.Title}\"";
        return button;
    }

    // The project items' ages, rewritten once a minute with the lines' own (RefreshInboxTimes); emptied with them on each
    // draw. A list, not keyed by task: the same task can be an item and a line at once, each with its own text.
    readonly List<(TextBlock Text, DateTimeOffset Since)> projectTimes = [];

    // THE ASSISTANT'S DO-NEXT LIST (step 2 of the design, AppState.ProjectNext): the text the project's assistant wrote
    // with `task project-next -`, e.g. "Merge stock#792, then answer the WEB-583 question", wrapped under the head, with
    // when it was written in the tooltip. Plain text: it names tasks in its own words, so there is no line to click.
    UIElement AssistantNext(ProjectNext next) => new TextBlock
    {
        Text = next.Text, FontSize = 11.5, Foreground = InboxLook.Ink2, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(18, 1, 6, 1), Tag = "task-group",
        ToolTip = $"The assistant's list, written at {next.At.LocalDateTime:HH:mm}",
    };

    // THE ASSISTANT'S WORDS ON THE LINE (step 2 of the design; the manager line it replaces was TasksWindow.Manager.cs):
    // one line, cut with an ellipsis, a click opens the assistant's page.
    Button AssistantSays(InboxProjectSummary project)
    {
        var words = project.AssistantSays.Value;
        var lead = Text(project.AssistantAsks ? "Asks" : "Says", 11.5, project.AssistantAsks ? InboxLook.Amber : InboxLook.Blue, FontWeights.SemiBold);
        lead.Width = 58;
        var content = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(lead, Dock.Left);
        content.Children.Add(lead);
        content.Children.Add(new TextBlock
        {
            Text = ManagerSession.OneLine(words, 200), FontSize = 11.5, Foreground = InboxLook.Ink2, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var button = InboxButton(content, $"{project.Name} assistant: {words}", () => Actions?.OpenAssistant?.Invoke(project.Project),
            new Thickness(4, 1, 6, 1), Brushes.Transparent, 5);
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(14, 0, 0, 0);
        button.Tag = "task-group";
        button.ToolTip = words;
        return button;
    }

    // The actions row (Core's ProjectAction): a small outlined button per action. The assistant's two count nothing and draw
    // in full ink. Close finished (Deskbar task d1e06aa0) shows how many tasks it would close beside its label; with none it
    // stays on the row, quiet and disabled, so the row does not jump around. While tasks it closed are in their undo window
    // an Undo button follows it: the project is usually folded, so its lines' own Undo is out of sight.
    // Last on the row, the project's Snooze menu (Deskbar task c6dc34b6, ProjectSnoozeButton).
    UIElement ProjectActions(TasksView view, InboxProjectSummary project)
    {
        var row = new WrapPanel { Margin = new Thickness(14, 3, 0, 0) };
        project.Actions.ToList().ForEach(action =>
        {
            var quiet = action.Kind == ProjectActionKind.CloseFinished && action.Count == 0;
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            // The Assistant action is never quiet (it always opens something), and carries the woken dot (step 2).
            if (action.Kind == ProjectActionKind.Assistant && project.AssistantUnread)
                label.Children.Add(new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = InboxLook.Amber, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            label.Children.Add(Text(action.Label, 11.5, quiet ? InboxLook.Ink3 : InboxLook.Ink));
            if (action.Count > 0) label.Children.Add(Text($"{action.Count}", 11.5, InboxLook.Ink3, FontWeights.Normal, new Thickness(5, 0, 0, 0)));
            row.Children.Add(ActionButton(label, $"{project.Name}: {action.Label}", () => RunProjectAction(project, action),
                ActionTip(project, action), enabled: !quiet));
            if (action.Kind == ProjectActionKind.CloseFinished && project.Closing.Count > 0)
            {
                var undo = new StackPanel { Orientation = Orientation.Horizontal };
                undo.Children.Add(Text(UndoText, 11.5, InboxLook.Blue));
                undo.Children.Add(Text($"{project.Closing.Count}", 11.5, InboxLook.Ink3, FontWeights.Normal, new Thickness(5, 0, 0, 0)));
                row.Children.Add(ActionButton(undo, $"{project.Name}: {UndoText} close finished", () => Actions?.UndoClosing?.Invoke(project.Project),
                    $"Bring back the {TaskCount(project.Closing.Count)} Close finished just closed", enabled: true));
            }
        });
        if (Actions?.SnoozeProject is not null) row.Children.Add(ProjectSnoozeButton(view, project.Project, project.Name));
        return row;
    }

    // --- a project's snooze (Deskbar task c6dc34b6, Petre: "make orgs snoozable, along with all their tasks. i'd hide
    // eurocredit, gepha on the weekends"; Core's ProjectSnoozes has the rules) -------------------------------------------

    // The Snooze button on a project's actions row and on its quiet line: the moon and "Snooze" (or "Snoozed" while it
    // sleeps), opening ProjectSnoozeMenu under it.
    Button ProjectSnoozeButton(TasksView view, Guid project, string name)
    {
        var asleep = view.SleepingProjects.Any(p => p.Project == project);
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new Border { Child = InboxMarks.Icon(InboxMarks.IconOf(InboxMark.Snoozed), 11, InboxLook.Ink2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        label.Children.Add(Text(asleep ? "Snoozed" : "Snooze", 11.5, InboxLook.Ink));
        Button? button = null;
        button = ActionButton(label, $"{name}: snooze", () => OpenProjectSnoozeMenu(view, project, button),
            asleep ? $"{name} is snoozed with all its tasks: wake it, or change when it wakes"
                : $"Hide {name} and every open task in it for a while, or every weekend; a task that asks you something meanwhile stays hidden until {name} wakes",
            enabled: true);
        AutomationProperties.SetAutomationId(button, $"inbox-project-{project}-snooze");
        return button;
    }

    // The menu: Wake now while it sleeps, then the task presets (TaskSnooze), then the every-weekend switch, ticked while on.
    // Internal, answering the menu, for the tests.
    internal ContextMenu OpenProjectSnoozeMenu(TasksView view, Guid project, UIElement? anchor)
    {
        var menu = anchor is null ? OwnMenus.AtPointer(this) : new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var now = Now().ToLocalTime();
        if (view.SleepingProjects.TryFirst(p => p.Project == project) is { HasValue: true, Value: var sleeping })
        {
            menu.Items.Add(Item("Wake now", () => Actions?.WakeProject?.Invoke(project)));
            var when = Item(char.ToUpperInvariant(sleeping.Text[0]) + sleeping.Text[1..]);
            when.IsEnabled = false;
            menu.Items.Add(when);
            menu.Items.Add(new Separator());
        }
        TaskSnooze.Choices.ToList().ForEach(choice =>
            menu.Items.Add(Item(TaskSnooze.Label(choice, now, TimeZoneInfo.Local.GetUtcOffset), () => Actions?.SnoozeProject?.Invoke(project, choice))));
        menu.Items.Add(new Separator());
        var weekends = view.WeekendProjects.Contains(project);
        var weekend = Item(ProjectSnoozes.WeekendsLabel, () => Actions?.SetProjectWeekends?.Invoke(project, !weekends));
        weekend.IsChecked = weekends;
        menu.Items.Add(weekend);
        OpenMenu(menu);
        return menu;
    }

    // THE SLEEPING PROJECTS' QUIET LINES, under the Inbox's lines: a sleeping project's tasks are all snoozed, so it has no
    // block and no line of its own above; this one line says it is there, when it wakes, how many of its tasks wait on
    // him meanwhile (Petre chose that they stay hidden until it wakes), and carries the same Snooze menu with Wake now.
    void DrawSleepingProjects(TasksView view) =>
        view.SleepingProjects.ToList().ForEach(sleeping =>
        {
            var line = new WrapPanel { Margin = new Thickness(18, 6, 10, 0), Tag = "task-group" };
            line.Children.Add(new Border { Child = InboxMarks.Icon(InboxMarks.IconOf(InboxMark.Snoozed), 11, InboxLook.Ink3), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            line.Children.Add(Text(sleeping.Name, 12.5, ProjectInk(view, sleeping.Project) ?? InboxLook.Ink2, FontWeights.SemiBold));
            line.Children.Add(Text($"  {sleeping.Text}", 12, InboxLook.Ink3, FontWeights.Normal));
            if (sleeping.Waiting > 0) line.Children.Add(Text($", {sleeping.Waiting} waiting on you", 12, InboxLook.Ink3, FontWeights.Normal));
            var snooze = ProjectSnoozeButton(view, sleeping.Project, sleeping.Name);
            snooze.Margin = new Thickness(10, 0, 0, 0);
            line.Children.Add(snooze);
            AutomationProperties.SetAutomationId(line, $"inbox-project-{sleeping.Project}-asleep");
            Rows.Children.Add(line);
        });

    // What the quiet lines and the menus' ticks draw, for the Inbox's redraw signature.
    static string SleepingSignature(TasksView view) =>
        string.Join(',', view.SleepingProjects.Select(p => $"{p.Project}{p.Name}{p.Text}{p.Waiting}"))
        + "|" + string.Join(',', view.WeekendProjects.Order());

    // One small outlined button of the actions row.
    Button ActionButton(UIElement label, string name, Action click, string tip, bool enabled)
    {
        var button = InboxButton(label, name, click, new Thickness(8, 2, 8, 2), Brushes.Transparent, 8, InboxLook.StrongLine);
        button.Margin = new Thickness(0, 0, 6, 0);
        button.Tag = "task-group";
        button.ToolTip = tip;
        button.IsEnabled = enabled;
        // A disabled button shows no tooltip unless told to; the quiet Close finished still says why it does nothing.
        ToolTipService.SetShowOnDisabled(button, true);
        return button;
    }

    static string TaskCount(int count) => count == 1 ? "1 task" : $"{count} tasks";

    static string ActionTip(InboxProjectSummary project, ProjectAction action) => action.Kind switch
    {
        ProjectActionKind.Assistant => $"Open {project.Name}'s assistant: it coordinates {project.Name}'s tasks and writes its do-next list",
        ProjectActionKind.WhatElse => $"Ask {project.Name}'s assistant what else you need to do here; its answer shows on this line",
        ProjectActionKind.MergeLoop => $"Open {project.Name}'s assistant with a loop that merges every open pull request that is not a draft and that nothing holds back (a red main, or tests a repository needs green), to start with Run here; the assistant hands each one that fails to its own task",
        ProjectActionKind.CloseFinished => action.Count == 0
            ? $"Nothing in {project.Name} to close: no finished task that is not pinned and waits on nothing"
            : $"Close {TaskCount(action.Count)} in {project.Name} that are finished, not pinned and wait on nothing (each can be undone for a few seconds)",
        _ => action.Label,
    };

    // What an action does. Step 2 of the design adds the assistant's actions here.
    void RunProjectAction(InboxProjectSummary project, ProjectAction action)
    {
        switch (action.Kind)
        {
            case ProjectActionKind.Assistant:
                Actions?.OpenAssistant?.Invoke(project.Project);
                break;
            case ProjectActionKind.WhatElse:
                Actions?.AskAssistant?.Invoke(project.Project);
                break;
            case ProjectActionKind.MergeLoop:
                Actions?.MergeLoop?.Invoke(project.Project);
                break;
            case ProjectActionKind.CloseFinished:
                Actions?.CloseFinished?.Invoke(project.Project, project.FinishedToClose);
                break;
        }
    }

    // What a project's line draws, for the Inbox's redraw signature.
    string ProjectSignature(InboxProjectSummary project) =>
        $"{project.Project}{project.Name}{project.Questions}/{project.Merges}/{project.Deploys}{PressedKind(project)}"
        // Every waiting line, since a pressed chip lists any of them (Deskbar task e72c3610), with its time.
        + $"[{string.Join(';', project.WaitingLines.Select(l => $"{l.Id}{l.Since:O}"))}]"
        + $"[{string.Join(';', project.DoNext.Select(l => $"{l.Id}{l.Section}{l.Mark}"))}]"
        // The lines a pressed merge chip lists for their green pull request (Deskbar task 626a3527).
        + $"[{string.Join(';', project.WithGreenPull.Order())}]"
        // The red main chips (Deskbar task f4561130): what each says, its tooltip and where its click goes.
        + $"[{string.Join(';', project.RedMains.Select(r => $"{r.Repository}{r.Red.Branch}{r.Red.Url}{r.Red.At:O}{string.Join(',', r.Red.Checks)}{r.OwnerTitle.GetValueOrDefault("")}{r.Anchor}{r.Home}"))}]"
        + project.Next.Map(n => $"[{n.At:O}{n.Text}]").GetValueOrDefault("")
        + $"[{project.AssistantSays.GetValueOrDefault("")}{project.AssistantAsks}{project.AssistantUnread}]"
        // Close finished's count and its Undo (Deskbar task d1e06aa0).
        + $"[{string.Join(';', project.FinishedToClose)}|{string.Join(';', project.Closing)}]";
}
