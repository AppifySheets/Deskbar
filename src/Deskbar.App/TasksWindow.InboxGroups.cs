using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE BAR'S GROUPS IN THE INBOX, AND THE RAILS DOWN ITS LEFT EDGE (Deskbar task 0392de7b, Petre: "give those workspaces
// their groups too, collapsible, so i'd collapse GPH and everything would collapse inside it; also, rails on the left,
// similar to how it's done in the bar").
//
// GROUPS: grouped by workspace under "Everywhere", the Inbox draws each workspace's lines as one block under its caption
// (TasksWindow.Inbox.cs, WorkspaceCaption). The bar puts workspaces in groups, and its order (view.Places) keeps a group's
// members together, so the blocks of one group already follow each other. A group caption is drawn above the first of
// them: a chevron, the group's name in capitals as the bar writes it, and the count of every member's lines. A click folds
// the whole group, every member's caption and lines, in every tab, the way a workspace's caption folds its own lines
// (TasksBoard.FoldWorkspace, the same saved set, under the group's id; InboxWorkspaceGroups.GroupCaptionAt has the rules).
// Folded, the caption says what is behind it, workspace by workspace ("GPH 9, Stock 2").
//
// RAILS: the bar's accent rail style ("try b", FloatingBar.FamilyBox and the row spine): each workspace row carries a 3 DIP
// rail in its colour down its left edge, and a group is a 1 DIP line in the group's colour beside its members' rails,
// tying them into one bracket. The Inbox draws the same: a rail beside each workspace's block, from its caption to its
// last line, and the group's line beside the rails of its members. They are drawn on a canvas laid over the list
// (InboxRails, TasksWindow.xaml), not inside the rows: the lines are Buttons straight in Rows that the drag, the reuse of
// lines between draws and the selection find by type and place, so wrapping them in a bordered panel would break those.
// The canvas is placed after each layout (PlaceInboxRails), from where the first and the last element of each block are.
public partial class TasksWindow
{
    // The room the rails take at the list's left edge while any is drawn: the group's 1 DIP line at 1, a 1 DIP gap (the
    // bar's FamilyGap), the workspace's 3 DIP rail at 3, and two DIP before the captions and lines, which keep their own
    // margins after it.
    const double RailRoom = 8, GroupLineLeft = 1, GroupLineWidth = 1, WorkspaceRailLeft = 3, WorkspaceRailWidth = 3;

    // One rail to draw: from the top of First to the bottom of Last, in Colour; the group's thin line or a workspace's rail.
    sealed record RailSpan(UIElement First, UIElement Last, Brush Colour, bool Group);

    IReadOnlyList<RailSpan> inboxRails = [];
    bool inboxRailsWired;

    // The workspace's group, read off the bar's order (WorkspaceChipMenu.Entries sets Group on each member), none for a
    // workspace on its own. The Recent row repeats workspaces with no group, so it is left out.
    static Func<Guid, Maybe<Guid>> GroupOfFor(TasksView view)
    {
        var groups = view.Places.Where(p => !p.IsGroup && !p.Recent && p.Workspace.HasValue && p.Group is not null)
            .GroupBy(p => p.Workspace.Value).ToDictionary(g => g.Key, g => g.First().Group!.Value);
        // A workspace in a project answers its project (Core's InboxProjects): the project's line is drawn where a group's
        // caption would be, and a bar group's caption is never drawn inside a project.
        return workspace => view.ProjectOfWorkspace.TryGetValue(workspace, out var project) ? project
            : groups.TryGetValue(workspace, out var group) ? group : Maybe<Guid>.None;
    }

    // The group's entry in the bar's order: its name and colour.
    static Maybe<WorkspaceChipMenu.Entry> GroupPlace(TasksView view, Guid group) =>
        view.Places.TryFirst(p => p.IsGroup && !p.Recent && p.Group == group);

    // A group's caption over its members' blocks (see the header). Built like WorkspaceCaption, so it hovers, reads and
    // is skipped by the keys the same way ("task-group"), with the name in the bar's capitals, a size smaller than a
    // workspace's name and in the group's colour, so the eye tells the two levels apart. Its item status says whether it
    // is folded, as the workspace caption's does.
    UIElement GroupCaption(TasksView view, InboxGroupRun run, bool folded, bool afterAnother)
    {
        var place = GroupPlace(view, run.Group);
        var name = place.Map(p => p.Name).GetValueOrDefault("Group");
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Border { Child = InboxMarks.Icon(folded ? "chevR" : "chevD", 10, InboxLook.Ink3), Width = 14, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(Text(name.ToUpperInvariant(), 12, place.Map(p => p.Colour).GetValueOrDefault(null) is { } own ? Theme.Ink(own) : InboxLook.Ink2, FontWeights.Bold));
        head.Children.Add(Text($"{run.Count}", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(7, 0, 0, 0)));
        var line = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(head, Dock.Left);
        line.Children.Add(head);
        var summary = GroupSummary(view, run);
        if (folded && summary.Length > 0)
            line.Children.Add(new TextBlock
            {
                Text = summary, FontSize = 11.5, Foreground = InboxLook.Ink3, Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            });
        var button = InboxButton(line, name, () => Actions?.FoldWorkspace?.Invoke(run.Group, !folded),
            new Thickness(0, 2, 6, 2), Brushes.Transparent, 5);
        // Folds on the press, not the release (TasksWindow.PressFold.cs, task 9e256388).
        PressToFold(button);
        // At the left edge and stretched, as WorkspaceCaption's (task 86b4716c has the why).
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Tag = "task-group";
        button.ToolTip = folded ? $"Show {name}'s workspaces: {summary}" : $"Fold {name}'s workspaces away, in every tab";
        AutomationProperties.SetItemStatus(button, folded ? "collapsed" : "expanded");
        AutomationProperties.SetAutomationId(button, $"inbox-group-{run.Group}");
        return new Border
        {
            BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(0, afterAnother ? 1 : 0, 0, 0),
            Margin = new Thickness(4, afterAnother ? 6 : 4, 10, 0), Padding = new Thickness(0, afterAnother ? 5 : 0, 0, 0),
            Child = button, Tag = "task-group",
        };
    }

    // What a folded group's caption says is behind it: each member workspace with its count, in the bar's order.
    static string GroupSummary(TasksView view, InboxGroupRun run) =>
        string.Join(", ", run.Workspaces.Select(w =>
            $"{w.Workspace.Bind(id => view.Places.TryFirst(p => !p.IsGroup && p.Workspace == id)).Map(p => p.Name).GetValueOrDefault("No workspace")} {w.Count}"));

    // The brush of a workspace's rail: its lane colour, as its caption's dot; none for the block with no workspace.
    static Brush? WorkspaceRailColour(TasksView view, Maybe<Guid> workspace) =>
        workspace.Bind(id => view.Places.TryFirst(p => !p.IsGroup && p.Workspace == id)).Map(p => p.Colour).GetValueOrDefault(null);

    // DrawInbox's record of the rails as it adds the rows: a span opens at a caption and closes where the next caption of
    // its level, or of the level above, begins, or where the grouped lines end. A span with nothing in it (a folded
    // group's, which opens nothing) is never drawn.
    sealed class RailRecorder(UIElementCollection rows)
    {
        readonly List<RailSpan> spans = [];
        (int Start, Brush Colour)? workspace;
        (int Start, Brush Colour, Guid Id)? group;

        public Guid? OpenGroup => group?.Id;
        public IReadOnlyList<RailSpan> Spans => spans;

        public void StartGroup(int start, Guid id, Brush? colour)
        {
            EndGroup(start);
            if (colour is not null) group = (start, colour, id);
        }

        public void StartWorkspace(int start, Brush? colour)
        {
            EndWorkspace(start);
            if (colour is not null) workspace = (start, colour);
        }

        public void EndGroup(int end)
        {
            if (group is { } open && end > open.Start) spans.Add(new RailSpan(rows[open.Start], rows[end - 1], open.Colour, true));
            group = null;
        }

        public void EndWorkspace(int end)
        {
            if (workspace is { } open && end > open.Start) spans.Add(new RailSpan(rows[open.Start], rows[end - 1], open.Colour, false));
            workspace = null;
        }

        public void EndAll(int end)
        {
            EndWorkspace(end);
            EndGroup(end);
        }
    }

    // Before every draw of the panel: DrawInbox records the rails anew. NOT CLEARED for an Inbox redraw (review finding,
    // the blink TasksWindow.StickyCaption.cs's header tells of): the new rails are placed after the layout pass, and WPF
    // renders between the two, so clearing here would show one frame with no rails on every status pulse. PlaceInboxRails
    // replaces the old ones then. Every other view clears them and puts the list back at the left edge.
    void ResetInboxRails(bool inbox)
    {
        if (!inboxRailsWired)
        {
            inboxRailsWired = true;
            // A line growing (its subtasks shown, a status line wrapping) or the panel resized moves every block below, and
            // a scroll moves them all: the canvas sits beside the scroller, not in its content (TasksWindow.xaml).
            Rows.SizeChanged += (_, _) => PlaceInboxRails();
            Scroller.ScrollChanged += (_, _) => PlaceInboxRails();
            Scroller.IsVisibleChanged += (_, _) => PlaceInboxRails();
        }
        inboxRails = [];
        if (inbox) return;
        InboxRails.Children.Clear();
        Rows.Margin = new Thickness(0, 0, 0, 8);
    }

    // DrawInbox's rails, kept and placed once the new rows are laid out. The list moves right by the rails' room only
    // while there are rails, so an Inbox of one workspace, or the List, keeps its old left edge.
    void RecordInboxRails(IReadOnlyList<RailSpan> spans)
    {
        inboxRails = spans;
        Rows.Margin = new Thickness(spans.Count > 0 ? RailRoom : 0, 0, 0, 8);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, PlaceInboxRails);
    }

    // Draws the recorded rails where their blocks are now (see the header). The rails sit in the room Rows' margin keeps,
    // inset a little at the ends and rounded as the bar's are, so two blocks one under the other read as two rails.
    void PlaceInboxRails()
    {
        InboxRails.Children.Clear();
        // Not over the Stats view, the Matrix or a page, which hide the scroller and leave the canvas in sight.
        if (inboxRails.Count == 0 || !Rows.IsVisible || !Scroller.IsVisible) return;
        inboxRails.Where(span => span.First.IsVisible && span.Last.IsVisible).ToList().ForEach(span =>
        {
            // From the caption's own row, not its hairline and the room above it (WorkspaceCaption's border and padding).
            var first = span.First is Border { Tag: "task-group", Child: UIElement inner } ? inner : span.First;
            var top = first.TranslatePoint(new Point(0, 0), InboxRails).Y;
            var bottom = span.Last.TranslatePoint(new Point(0, span.Last.RenderSize.Height), InboxRails).Y;
            var inset = span.Group ? 1 : 2;
            var height = bottom - top - 2 * inset;
            if (height <= 0) return;
            var rail = new Border
            {
                Width = span.Group ? GroupLineWidth : WorkspaceRailWidth,
                Height = height,
                Background = span.Colour,
                CornerRadius = new CornerRadius(span.Group ? 0 : 1.5),
                // The workspaces' rails a little quieter than the group's line, as the bar fades the rails of rows left
                // alone: a column of full-strength colour down the list would be its loudest element.
                Opacity = span.Group ? 1 : 0.8,
            };
            Canvas.SetLeft(rail, span.Group ? GroupLineLeft : WorkspaceRailLeft);
            Canvas.SetTop(rail, top + inset);
            InboxRails.Children.Add(rail);
        });
    }
}
