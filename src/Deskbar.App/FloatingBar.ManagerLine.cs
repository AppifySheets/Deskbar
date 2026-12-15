using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Deskbar.App;

// THE MANAGER LINE ON THE BAR (task 61e4d143; Core's ManagerQuestion has the rules, ManagerLook the colours). While the
// manager has a question open for the user, or an unread answer to their message, the bar's task list shows it as one
// line above every task line, built like a task line (the 3 DIP stripe, the tint) but violet, and with a ring where a
// task line has its tick box: the manager is not a task, so there is nothing to tick off. It sits outside the scrolling
// viewer (taskManagerHost, between the add row and the lines), so it is always in sight.
//
// ONE ROW AND A ✕ (task 57c10842, Petre: "that manager thing gets in the way, and that tooltip too"; asked how it should
// get out of the way, "One line on the bar, with an x"). It used to wrap to two rows and carry a tooltip that repeated a
// usage note and then the whole text. Now:
//   * the text is one row, cut with "…";
//   * the tooltip is only the text itself, and opens only when the row cut it (ToolTipOpening below cancels it
//     otherwise), as the workspace chips' tooltips do since d31fe0a2;
//   * a ✕ at the right end takes the line off the bar. On an answer that is reading it: DismissManagerAnswer marks it
//     read (ManagerQuestion.Seen, what opening the manager does), so the panel's line goes too. A question, or a
//     permission question, is only hidden on this bar (dismissedManagerAsk): the manager still waits for the reply, the
//     tasks panel still shows it, and a new or changed question comes back. Nothing about a question is cleared by a ✕,
//     since only the user's reply settles it (ManagerQuestion.AfterPrompt). The hide lives in memory, so a restart shows
//     the question again, which is the safe side for a question nobody answered.
//
// A click on the rest opens the manager (OpenManager, the Manager button's own click), with the list's click guard,
// since the line can slide under the pointer like any other. Nothing else: no drag, no menu, no double-click. Opening the
// manager does not clear the question; the user's reply to it does (ManagerQuestion.AfterPrompt).
public partial class FloatingBar
{
    /// <summary>
    /// The manager's open question, or null while it has none (ManagerRecord.Question). Read on every paint of the list;
    /// asking, replacing or clearing it saves the state, whose change repaints the list. Null shows no line.
    /// </summary>
    internal Func<ManagerAsk?>? ManagerAsks { get; init; }

    /// <summary>
    /// The ✕ on a "Manager answered" line (task 57c10842): marks the answer read, as opening the manager does
    /// (ManagerQuestion.Seen), which saves the state and repaints the list without the line. Null hides the answer only on
    /// this bar, as a question's ✕ does.
    /// </summary>
    internal Action? DismissManagerAnswer { get; init; }

    // The line's place in the list (built with the list, FloatingBar.TaskList.cs).
    Border? taskManagerHost;

    // The question the ✕ hid from this bar, or null. Compared with the whole ManagerAsk (a record: text, time and kind),
    // so the same question stays hidden through every repaint and a new or reworded one shows again.
    ManagerAsk? dismissedManagerAsk;

    // Fills the host with the line for `ask`, or empties and collapses it. Without an OpenManager there is no manager to
    // open, so no line either; nor for the question the ✕ hid.
    void PaintManagerLine(ManagerAsk? ask)
    {
        if (taskManagerHost is null) return;
        var shows = ask is not null && OpenManager is not null && ask != dismissedManagerAsk;
        taskManagerHost.Child = shows ? ManagerLine(ask!) : null;
        taskManagerHost.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
    }

    // The ✕: an answer is marked read where the App can (its saved state repaints the list); everything else, and an
    // answer with no App behind it, is hidden on this bar and the line collapsed at once.
    void DismissManagerLine(ManagerAsk ask)
    {
        if (ask.Answered && DismissManagerAnswer is { } read)
        {
            read();
            return;
        }
        dismissedManagerAsk = ask;
        // A whole paint, not PaintManagerLine alone: the rows below move up into the freed row, so the places key
        // (which keys on the line being SHOWN, not merely asked) starts the click guard, and a docked bar is fitted again.
        lastTaskListShape = null;
        PaintTaskList();
    }

    Button ManagerLine(ManagerAsk ask)
    {
        var lineHeight = TaskTextLineHeight;
        // ONE row (task 57c10842): no wrap, cut with "…". Its height is the task text's line height, so the row stands
        // as tall as a one-row task line.
        var text = new TextBlock
        {
            Tag = "manager-line-text",
            FontSize = Text(9.5),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = lineHeight,
            Height = lineHeight,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 0, 4, 0),
            Foreground = ManagerLook.TitleInk,
        };
        text.Inlines.Add(new Run("Manager") { FontWeight = FontWeights.SemiBold });
        // An answer says so (task 2c5de076); a question keeps the line as it was, "Manager" and the question.
        if (ask.Answered) text.Inlines.Add(new Run(" answered") { FontWeight = FontWeights.SemiBold });
        text.Inlines.Add(new Run(TaskDetailSeparator) { Foreground = ManagerLook.QuestionInk });
        var words = ask.Question.ReplaceLineEndings(" ");
        text.Inlines.Add(new Run(words) { Foreground = ManagerLook.QuestionInk });

        var dismiss = TaskButton(ask.Answered ? "Dismiss the answer" : "Hide from the bar",
            new TextBlock { Tag = "manager-line-dismiss", Text = "✕", Foreground = ManagerLook.QuestionInk, FontSize = Text(8.5), Margin = new Thickness(4, 0, 2, 0) },
            () => DismissManagerLine(ask),
            ask.Answered ? "Dismiss: marks the answer read" : "Hide from the bar; it stays in the tasks panel",
            TaskClickIgnored);
        dismiss.VerticalAlignment = VerticalAlignment.Top;
        dismiss.Height = lineHeight;

        var face = new DockPanel
        {
            LastChildFill = true,
            Children = { ManagerRing(lineHeight), dismiss, text },
        };
        DockPanel.SetDock(face.Children[0], Dock.Left);
        DockPanel.SetDock(dismiss, Dock.Right);
        var edge = new Border
        {
            Tag = "manager-line",
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = ManagerLook.Stripe,
            Background = ManagerLook.BarTint,
            CornerRadius = new CornerRadius(4),
            // As a task line's edge (TaskLineButton), plus the 2 DIP its selection frame takes on the left, so the
            // manager line's text starts where the task lines' text does.
            Padding = new Thickness(5, 1, 3, 1),
            Margin = new Thickness(2, 0, 0, 0),
            Child = face,
        };
        // The tooltip is the text alone, no usage note (task 57c10842), and only when the row cut it: the tooltip is
        // cancelled on opening while the text fits. Decided when it opens, since the row's width follows the bar's.
        var button = TaskButton($"Manager {ask.Verb}", edge, () => OpenManager?.Invoke(), words, TaskClickIgnored);
        button.ToolTipOpening += (_, e) =>
        {
            if (!Cut(text)) e.Handled = true;
        };
        button.Template = TaskLineTemplate;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Top;
        // The 1 DIP under it that parts two task lines, and the group gap above the first task line follows it anyway.
        button.Margin = new Thickness(0, 0, 0, 1);
        AutomationProperties.SetName(button, $"Manager {ask.Verb}: {ask.Question}");
        return button;
    }

    // Whether the one-row text is wider than the room it has, so it shows cut with "…". Measured on an unbounded copy of
    // its runs in the same font, against the width the row gave it (as WorkspaceChipMenu.Trimmed measures a chip's name).
    static bool Cut(TextBlock text)
    {
        var probe = new TextBlock { FontSize = text.FontSize, FontFamily = text.FontFamily, TextWrapping = TextWrapping.NoWrap };
        text.Inlines.OfType<Run>().ToList()
            .ForEach(run => probe.Inlines.Add(new Run(run.Text) { FontWeight = run.FontWeight }));
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width > text.ActualWidth + 0.5;
    }

    // The ring where a task line has its tick box: a 11 DIP circle with a dot in it, in the stripe's violet, centred on
    // the first text line as the tick box is.
    static FrameworkElement ManagerRing(double lineHeight) => new Canvas
    {
        Tag = "manager-ring",
        Width = 11,
        Height = 11,
        Margin = new Thickness(1, Math.Max(0, (lineHeight - 11) / 2), 1, 0),
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
        Children =
        {
            new Ellipse { Width = 9, Height = 9, Stroke = ManagerLook.Stripe, StrokeThickness = 1.4, Margin = new Thickness(1) },
            new Ellipse { Width = 3.4, Height = 3.4, Fill = ManagerLook.Stripe, Margin = new Thickness(3.8) },
        },
    };
}
