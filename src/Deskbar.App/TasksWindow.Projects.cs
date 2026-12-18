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
//   * the actions row, always there so the row does not jump around: the assistant's actions (step 2) and Close finished
//     (Deskbar task d1e06aa0), with an Undo beside it while what it closed can still come back. Step 1's Merge
//     commands button became the user's merge-commands skill on 2026-12-16 (Core's MergeCommands says why).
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

    // The actions row (Core's ProjectAction): a small outlined button per action. The assistant's two count nothing and draw
    // in full ink. Close finished (Deskbar task d1e06aa0) shows how many tasks it would close beside its label; with none it
    // stays on the row, quiet and disabled, so the row does not jump around. While tasks it closed are in their undo window
    // an Undo button follows it: the project is usually folded, so its lines' own Undo is out of sight.
    UIElement ProjectActions(InboxProjectSummary project)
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
        return row;
    }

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
            case ProjectActionKind.CloseFinished:
                Actions?.CloseFinished?.Invoke(project.Project, project.FinishedToClose);
                break;
        }
    }

    // What a project's line draws, for the Inbox's redraw signature.
    static string ProjectSignature(InboxProjectSummary project) =>
        $"{project.Project}{project.Name}{project.Questions}/{project.Merges}/{project.Deploys}"
        + $"[{string.Join(';', project.DoNext.Select(l => $"{l.Id}{l.Section}{l.Mark}"))}]"
        + project.Next.Map(n => $"[{n.At:O}{n.Text}]").GetValueOrDefault("")
        + $"[{project.AssistantSays.GetValueOrDefault("")}{project.AssistantAsks}{project.AssistantUnread}]"
        // Close finished's count and its Undo (Deskbar task d1e06aa0).
        + $"[{string.Join(';', project.FinishedToClose)}|{string.Join(';', project.Closing)}]";
}
