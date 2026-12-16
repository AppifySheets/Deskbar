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
//     a chevron, the name, how many lines the project has in this tab, and what waits on him ("2 questions · 1 to merge");
//   * the do-next list: the first tasks that wait on him, in the Inbox's section order, each a click away from its page
//     (step 2's assistant writes this list; until then Core's fallback picks it);
//   * the actions row, always there (a count of 0 draws an action quiet, so the row does not jump around): Merge commands
//     in this step, the assistant's actions in step 2.
public partial class TasksWindow
{
    UIElement ProjectCaption(TasksView view, InboxProjectSummary project, InboxGroupRun run, bool folded, bool afterAnother)
    {
        var body = new StackPanel();
        body.Children.Add(ProjectHead(project, run, folded));
        // What the project's assistant says (step 2): its question (amber, it waits on him) or its answer to read; a click
        // opens its page, where he answers or reads the rest.
        if (project.AssistantSays.HasValue) body.Children.Add(AssistantSays(project));
        var rows = view.Groups.SelectMany(g => g.Rows).DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        // The assistant's own list when it wrote one today (step 2, `task project-next`), else the one Core picks.
        if (project.Next.HasValue) body.Children.Add(AssistantNext(project.Next.Value));
        else project.DoNext.Where(l => rows.ContainsKey(l.Id)).ToList()
            .ForEach(line => body.Children.Add(DoNextItem(line, rows[line.Id].Title)));
        body.Children.Add(ProjectActions(project));
        return new Border
        {
            BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(0, afterAnother ? 1 : 0, 0, 0),
            Margin = new Thickness(4, afterAnother ? 6 : 4, 10, 0), Padding = new Thickness(0, afterAnother ? 5 : 0, 0, 2),
            Child = body, Tag = "task-group",
        };
    }

    // The head: a click folds or opens the project (the same path as a group's caption, TasksBoard.FoldWorkspace).
    Button ProjectHead(InboxProjectSummary project, InboxGroupRun run, bool folded)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Border { Child = InboxMarks.Icon(folded ? "chevR" : "chevD", 10, InboxLook.Ink3), Width = 14, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(Text(project.Name, 13, InboxLook.Ink, FontWeights.Bold));
        head.Children.Add(Text($"{run.Count}", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(7, 0, 0, 0)));
        head.Children.Add(Text(WaitingText(project), 12, project.Waiting > 0 ? InboxLook.Amber : InboxLook.Ink3, FontWeights.Normal,
            new Thickness(12, 0, 0, 0)));
        var button = InboxButton(head, project.Name, () => FoldProject(project.Project, folded),
            new Thickness(0, 2, 6, 2), Brushes.Transparent, 5);
        // At the left edge and stretched, as the group's caption (GroupCaption).
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Tag = "task-group";
        button.ToolTip = folded ? $"Show {project.Name}'s tasks" : $"Fold {project.Name}'s tasks behind this line, in every tab";
        AutomationProperties.SetItemStatus(button, folded ? "collapsed" : "expanded");
        AutomationProperties.SetAutomationId(button, $"inbox-project-{project.Project}");
        return button;
    }

    // A click on a project's head. Open only for the draw (the page of one of its tasks is open, FoldedNow), it is not saved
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

    // What waits on him, in the bar's words and order: questions, to merge, to deploy; or that nothing does.
    static string WaitingText(InboxProjectSummary project) =>
        project.Waiting == 0 ? "nothing waits on you"
        : string.Join(" · ", new[]
            {
                (project.Questions, project.Questions == 1 ? "question" : "questions"),
                (project.Merges, "to merge"),
                (project.Deploys, "to deploy"),
            }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}"));

    // One do-next item: what to do (by the part of the Inbox it waits in) and the task's title; a click opens its page, as
    // a click on its line does (OpenInboxPage).
    Button DoNextItem(InboxLine line, string title)
    {
        var verb = InboxProjects.WaitingSection(line).Map(section => section switch
        {
            InboxSection.Permissions => "Allow",
            InboxSection.Questions => "Answer",
            InboxSection.WentQuiet => "Look at",
            InboxSection.FixesRedMain or InboxSection.Merges => "Merge",
            InboxSection.Deploys => "Deploy",
            _ => "Open",
        }).GetValueOrDefault("Open");
        var content = new DockPanel { LastChildFill = true };
        var lead = Text(verb, 11.5, InboxLook.Amber, FontWeights.SemiBold);
        lead.Width = 58;
        DockPanel.SetDock(lead, Dock.Left);
        content.Children.Add(lead);
        content.Children.Add(new TextBlock
        {
            Text = title, FontSize = 11.5, Foreground = InboxLook.Ink2, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var button = InboxButton(content, $"{verb} {title}", () => OpenInboxPage(line.Id), new Thickness(4, 1, 6, 1), Brushes.Transparent, 5);
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(14, 0, 0, 0);
        button.Tag = "task-group";
        button.ToolTip = $"Open \"{title}\"";
        return button;
    }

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

    // The actions row (Core's ProjectAction): a small outlined button per action, its count beside its label, quiet at 0.
    UIElement ProjectActions(InboxProjectSummary project)
    {
        var row = new WrapPanel { Margin = new Thickness(14, 3, 0, 0) };
        project.Actions.ToList().ForEach(action =>
        {
            var ink = action.Count > 0 ? InboxLook.Ink : InboxLook.Ink3;
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            // The Assistant action is never quiet (it always opens something), and carries the woken dot (step 2).
            if (action.Kind == ProjectActionKind.Assistant && project.AssistantUnread)
                label.Children.Add(new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = InboxLook.Amber, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            label.Children.Add(Text(action.Label, 11.5, action.Kind == ProjectActionKind.MergeCommands ? ink : InboxLook.Ink));
            // Only Merge commands counts something; the assistant's actions draw no number.
            if (action.Kind == ProjectActionKind.MergeCommands)
                label.Children.Add(Text($"{action.Count}", 11.5, ink, FontWeights.SemiBold, new Thickness(5, 0, 0, 0)));
            var button = InboxButton(label, $"{project.Name}: {action.Label}", () => RunProjectAction(project, action),
                new Thickness(8, 2, 8, 2), Brushes.Transparent, 8, InboxLook.StrongLine);
            button.Margin = new Thickness(0, 0, 6, 0);
            button.Tag = "task-group";
            button.ToolTip = ActionTip(project, action);
            row.Children.Add(button);
        });
        return row;
    }

    static string ActionTip(InboxProjectSummary project, ProjectAction action) => action.Kind switch
    {
        ProjectActionKind.MergeCommands => action.Count == 0
            ? $"No pull request of {project.Name} waits on your merge"
            : $"The gh commands that merge {project.Name}'s {action.Count} pull request{(action.Count == 1 ? "" : "s")} waiting on you",
        ProjectActionKind.Assistant => $"Open {project.Name}'s assistant: it coordinates {project.Name}'s tasks and writes its do-next list",
        ProjectActionKind.WhatElse => $"Ask {project.Name}'s assistant what else you need to do here; its answer shows on this line",
        _ => action.Label,
    };

    // What an action does. Step 2 of the design adds the assistant's actions here.
    void RunProjectAction(InboxProjectSummary project, ProjectAction action)
    {
        switch (action.Kind)
        {
            case ProjectActionKind.MergeCommands:
                ShowMergeCommands(project);
                break;
            case ProjectActionKind.Assistant:
                Actions?.OpenAssistant?.Invoke(project.Project);
                break;
            case ProjectActionKind.WhatElse:
                Actions?.AskAssistant?.Invoke(project.Project);
                break;
        }
    }

    // MERGE COMMANDS (Core's MergeCommands): the pull requests the project's tasks ask him to merge, with their links, and
    // the gh command for each, in a small window he can copy from. Deskbar merges nothing: the commands are his to run.
    // `deskbar.cmd project merge-commands <name>` prints the same text.
    void ShowMergeCommands(InboxProjectSummary project)
    {
        var text = MergeCommands.Text(project.Name, project.ReadyToMerge);
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12.5, Background = InboxLook.Surface, Foreground = InboxLook.Ink, BorderThickness = new Thickness(0),
            Padding = new Thickness(10), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        // The links, clickable: a TextBox draws none, so each pull request gets a link under the text.
        var links = new WrapPanel { Margin = new Thickness(10, 6, 10, 0) };
        project.ReadyToMerge.ToList().ForEach(pull =>
        {
            var link = new TextBlock { Margin = new Thickness(0, 0, 14, 4) };
            var hyperlink = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(pull.Link.Label)) { NavigateUri = new Uri(pull.Link.Url), Foreground = InboxLook.Blue };
            // Opened as a link in that task's text opens (in the task's workspace, LinkOpener).
            hyperlink.RequestNavigate += (_, e) => LinkOpener(pull.Task)?.Invoke(e.Uri);
            link.Inlines.Add(hyperlink);
            links.Children.Add(link);
        });
        var window = new Window
        {
            Title = $"{project.Name}: merge commands", Width = 720, Height = 360, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = InboxLook.Background,
        };
        var copy = new Button { Content = "Copy commands", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Right };
        copy.Click += (_, _) =>
        {
            // Only the commands, one per line, ready to paste into a shell.
            // Another program can hold the clipboard (CLIPBRD_E_CANT_OPEN), as every copy in the app allows for.
            copy.Content = Result.Try(() => Clipboard.SetText(string.Join(Environment.NewLine, project.ReadyToMerge.Select(p => MergeCommands.Command(p.Link)))))
                .IsSuccess ? "Copied" : "Could not copy; try again";
        };
        copy.IsEnabled = project.ReadyToMerge.Count > 0;
        var dock = new DockPanel();
        DockPanel.SetDock(copy, Dock.Bottom);
        DockPanel.SetDock(links, Dock.Bottom);
        dock.Children.Add(copy);
        dock.Children.Add(links);
        dock.Children.Add(box);
        window.Content = dock;
        window.Show();
    }

    // What a project's line draws, for the Inbox's redraw signature.
    static string ProjectSignature(InboxProjectSummary project) =>
        $"{project.Project}{project.Name}{project.Questions}/{project.Merges}/{project.Deploys}"
        + $"[{string.Join(';', project.DoNext.Select(l => $"{l.Id}{l.Section}{l.Mark}"))}]"
        + project.Next.Map(n => $"[{n.At:O}{n.Text}]").GetValueOrDefault("")
        + $"[{project.AssistantSays.GetValueOrDefault("")}{project.AssistantAsks}{project.AssistantUnread}]"
        + $"[{string.Join(';', project.ReadyToMerge.Select(p => p.Link.Key))}]";
}
