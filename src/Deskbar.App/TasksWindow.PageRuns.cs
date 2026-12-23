using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE RUNS ON A TASK'S PAGE (Deskbar task 385a564c; PageRuns has the story). A command started with "Run here" shows on
// its task's page in the docked area, just above the comment box (DockBottom), where it is in view however long the chat:
// one block per run, its command and state on a line, and its output under it in a box that follows its end as it grows.
//
//   while it runs   "Running" and the command's first line, Stop (for a run on this PC, and since Deskbar-reports #129 for
//                   a hosted session's run on a server that can stop one), and the output as it comes.
//   once it ends    exit 0 with its output sent on: the block closes itself (PageRuns.Start, Deskbar task 0c30019d), as
//                   the chat already holds the output. Otherwise "Exit 3" (amber), a private run's "Exit 0", or why it did
//                   not finish; × takes the block away. A later Run here of the same command replaces an ended block.
//
// ITS OUTPUT IN PLACE, NEVER A REDRAW. A run starting or closing is the user's own click (Run here, ×, or the end of a
// run they started), so it redraws the page as any click does: the page's signature counts the task's runs
// (PageRunsSignature), and WatchPageRuns presents the view again, which waits for the press's release (MustWait). The
// draw builds a host for the runs (PageRunsFor), only while there are any, so a page with none has nothing more in its
// docked area. From then on a run's output updates its own box, sampled so a chatty command does not set the text a thousand times a second. Nothing here calls Draw, so the
// chat, the scroll place, the draft and the keyboard are left alone (the Inbox page's rules in CLAUDE.md). The window
// holds the subscriptions of the host on show (pageRunsWatch) and lets the previous ones go when a redraw makes a new host.
public partial class TasksWindow
{
    /// <summary>The Tag of the host of a page's runs, for the tests.</summary>
    internal const string PageRunsTag = "page-runs";

    /// <summary>The Tag of one run's block on the page, for the tests.</summary>
    internal const string PageRunTag = "page-run";

    /// <summary>The Tag of a run's output box, for the tests.</summary>
    internal const string PageRunOutputTag = "page-run-output";

    // How often a run's box takes the output that came: often enough to read as live, rare enough to cost nothing.
    static readonly TimeSpan PageRunRefresh = TimeSpan.FromMilliseconds(150);

    // The subscriptions of the host of runs on show; a redraw replaces it.
    readonly SerialDisposable pageRunsWatch = new();

    // The window's watch of runs starting and closing (WatchPageRuns); for as long as the window lives.
    readonly IDisposable pageRunsStarted;

    // The runs of the page on show, as the signature reads them: which task, and which runs it has.
    string PageRunsSignature =>
        RunsPage is { } page ? $"{page}:{string.Join(",", PageRuns.Shared.Of(page).Select(r => r.GetHashCode()))}" : "";

    // The page whose runs show: a task's page, or the assistant's (Deskbar task e9aff00f: its merge loop runs with Run
    // here, keyed by its project's id so two assistants' pages never show each other's runs), which shows while no task page
    // is open.
    Guid? RunsPage => inboxPage ?? (managerPage ? ManagerRunsPage : null);

    Guid ManagerRunsPage => Actions?.ManagerRunsPage?.Invoke() ?? ManagerSession.PageId;

    // Wired once, in the constructor: a run starting or closing on the page on show presents the view again, which draws
    // it, since PageRunsSignature changed, once any press has been released.
    IDisposable WatchPageRuns() =>
        PageRuns.Shared.Changed.Where(task => task == RunsPage).Subscribe(_ =>
        {
            if (latest is not null) Present(latest);
        });

    // The host of the task's runs, for DockBottom; null while it has none.
    StackPanel? PageRunsFor(Guid task)
    {
        if (PageRuns.Shared.Of(task).Count == 0)
        {
            pageRunsWatch.Disposable = null;
            return null;
        }
        var host = new StackPanel { Tag = PageRunsTag };
        var watching = new CompositeDisposable();
        pageRunsWatch.Disposable = watching;
        var runs = new SerialDisposable();
        watching.Add(runs);
        void Fill()
        {
            var each = new CompositeDisposable();
            runs.Disposable = each;
            host.Children.Clear();
            PageRuns.Shared.Of(task).ToList().ForEach(run => host.Children.Add(PageRunBlock(run, each)));
        }
        Fill();
        return host;
    }

    // One run's block: its line (state, command, Stop or ×) and its output.
    Border PageRunBlock(PageRun run, CompositeDisposable subscriptions)
    {
        var state = Text("", 12, InboxLook.Ink2, FontWeights.SemiBold);
        var command = Text(FirstLine(run.Run.Command), 12, InboxLook.Ink3, margin: new Thickness(8, 0, 0, 0));
        command.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        command.TextTrimming = TextTrimming.CharacterEllipsis;
        command.ToolTip = run.Run.Command;
        var stop = InboxButton(Text("Stop", 11.5, InboxLook.Ink2), "Stop the run", run.Stop, new Thickness(9, 2, 9, 2),
            Brushes.Transparent, 11, InboxLook.StrongLine, ClickIgnored);
        stop.ToolTip = "End the command and what it started. Nothing goes back to the session";
        var close = InboxButton(Text("×", 13, InboxLook.Ink3), "Close the run", () => PageRuns.Shared.Close(run), new Thickness(7, 0, 7, 1),
            Brushes.Transparent, 11, null, ClickIgnored);
        close.ToolTip = "Take this run off the page";
        var ends = new StackPanel { Orientation = Orientation.Horizontal, Children = { stop, close } };
        var line = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(ends, Dock.Right);
        line.Children.Add(ends);
        line.Children.Add(Row(state, command));
        var output = new TextBox
        {
            Tag = PageRunOutputTag,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 180,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Foreground = InboxLook.Ink2,
            Background = InboxLook.Surface,
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
        };
        // Shows the run as it is now. The box follows the end while the reader is at it, and stays put once they scroll up.
        void Show()
        {
            var atEnd = output.VerticalOffset + output.ViewportHeight >= output.ExtentHeight - 2;
            var text = CommandRun.Clean(run.Text);
            if (output.Text != text) output.Text = text;
            output.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (atEnd) output.ScrollToEnd();
            (state.Text, state.Foreground) = PageRunState(run);
            stop.Visibility = run.CanStop ? Visibility.Visible : Visibility.Collapsed;
            close.Visibility = run.Running ? Visibility.Collapsed : Visibility.Visible;
            if (!run.Running) command.ToolTip = run.Run.Command + "\n\n" + (run.Failed ?? EndedText(run));
        }
        Show();
        subscriptions.Add(run.Changed.Sample(PageRunRefresh).ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)).Subscribe(_ => Show()));
        // The end shows at once: Sample would hold the last change until the next tick, and a run's end is one change.
        subscriptions.Add(run.Changed.Where(_ => !run.Running).Subscribe(_ => Show()));
        return new Border
        {
            Tag = PageRunTag,
            Padding = new Thickness(10, 7, 10, 7),
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new StackPanel { Children = { line, output } },
        };
    }

    // The state at the head of a run's block, and its colour.
    static (string Text, Brush Ink) PageRunState(PageRun run) =>
        run.Running ? ("Running", InboxLook.Blue)
        : run.Failed is not null ? (run.Failed == PageRun.StoppedText ? "Stopped" : "Did not finish", InboxLook.Amber)
        : run.ExitCode == 0 ? ("Exit 0", InboxLook.Green)
        : ($"Exit {run.ExitCode}", InboxLook.Amber);

    // What an ended run did with its output, for its hover.
    string EndedText(PageRun run) =>
        run.Run.Private ? "Only its exit code went back to the session." : managerPage ? "Its output went to the assistant." : "Its output went back to the session as your reply.";

    // The command's first line, with "…" when there is more.
    static string FirstLine(string command)
    {
        var lines = command.Trim().ReplaceLineEndings("\n").Split('\n');
        return lines.Length > 1 ? lines[0] + " …" : lines[0];
    }
}
