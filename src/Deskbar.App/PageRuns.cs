using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A COMMAND RUN ON THE TASK'S PAGE, NOT IN A TERMINAL (Deskbar task 385a564c). Petre, on the Run button: "can we have an
// option, another run button, that will launch the terminal and show me its progress within the task window, not a second
// terminal window?", then picked "Two separate buttons" over making the page the left click. So beside Run (a terminal, as
// before) stands "Run here" (MarkdownBlocks.RunButtons), and its run is one of these.
//
// HOW ONE GOES. ClaudeTaskActions.RunInPage starts it: on this PC headless, through the very runner a paired server uses
// for a hosted session's command (Remote.HostedCommandRuns: the same wrapper scripts, no window, stdin closed, so a prompt
// reads the end of its input rather than waiting for a key nobody can press); for a hosted session on its server, as Run
// does, with the pieces that come over the link handed here instead of to a mirror window. Each piece is appended to its
// PageRun as it comes, on the UI thread, and the page's docked area (TasksWindow.PageRuns.cs) shows the run's output as it
// grows, above the comment box. When it ends, its output goes back to the session as the user's reply, exactly as a
// terminal run's does: the page only shows what the reply will be.
//
// WHY A STORE OUTSIDE THE PAGE. The page is rebuilt on every change of the board (TasksWindow.Draw), and a poll never
// redraws it (CLAUDE.md, the Inbox page's rules). So the output cannot live in an element: it lives here, keyed by task,
// and each draw of the page builds a view that reads it and then follows it in place (TasksWindow.WatchPageRuns), never
// asking for a redraw. One app-wide store (Shared), since the runs outlive any one window, and every window that shows
// the task's page shows the same runs.
//
// Everything here runs on the UI thread: ClaudeTaskActions schedules every change on its UI scheduler.

/// <summary>One command run on a task's page: its output so far, and how it ended once it has.</summary>
internal sealed class PageRun(Guid task, CommandToRun run)
{
    /// <summary>
    /// The most characters a run keeps: the end of its output. The view shows CommandRun.Clean of it, which keeps less
    /// still; this only bounds the memory of a command that prints for hours.
    /// </summary>
    internal const int MostCharacters = 200_000;

    readonly StringBuilder text = new();
    readonly Subject<Unit> changed = new();
    // What Stop does; it answers whether it stopped the run (false: the run had ended already, and its end is on the way).
    Func<bool>? stop;

    public Guid Task { get; } = task;
    public CommandToRun Run { get; } = run;

    /// <summary>The output as it came, its end kept past <see cref="MostCharacters"/>.</summary>
    public string Text => text.ToString();

    /// <summary>The command's exit code, once it has ended.</summary>
    public int? ExitCode { get; private set; }

    /// <summary>Why the run did not finish (it could not start, the link dropped, the user stopped it).</summary>
    public string? Failed { get; private set; }

    public bool Running => ExitCode is null && Failed is null;

    /// <summary>
    /// Whether Stop can end it: a run still going, on this PC or on a server that can stop one (LinkFeatures.RunStop,
    /// Deskbar-reports #129). An older server's run cannot be stopped from here.
    /// </summary>
    public bool CanStop => Running && stop is not null;

    /// <summary>Raised on every change: a piece of output, the end, a failure.</summary>
    public IObservable<Unit> Changed => changed;

    internal void Append(string piece)
    {
        if (!Running || piece.Length == 0) return;
        text.Append(piece);
        if (text.Length > MostCharacters) text.Remove(0, text.Length - MostCharacters);
        changed.OnNext(Unit.Default);
    }

    internal void End(int code)
    {
        if (!Running) return;
        ExitCode = code;
        stop = null;
        changed.OnNext(Unit.Default);
    }

    internal void Fail(string why)
    {
        if (!Running) return;
        Failed = why;
        stop = null;
        changed.OnNext(Unit.Default);
    }

    /// <summary>What Stop does for this run (ClaudeTaskActions: end the headless process and its children).</summary>
    internal void StopWith(Action stopping) => StopWith(() =>
    {
        stopping();
        return true;
    });

    /// <summary>
    /// What Stop does for a hosted session's run (RunMirror.Stoppable, Deskbar-reports #129): it answers false when the
    /// run's end won the race, and the page then waits for that end instead of saying it was stopped.
    /// </summary>
    internal void StopWith(Func<bool> stopping)
    {
        if (!Running) return;
        stop = stopping;
        changed.OnNext(Unit.Default);
    }

    /// <summary>Stops the run, if it still can be: its process tree goes, and no reply goes to the session.</summary>
    public void Stop()
    {
        var stopping = stop;
        stop = null;
        // A run whose end won the race stays Running, with no Stop, until its end comes (End or Fail).
        if (stopping?.Invoke() == false)
        {
            changed.OnNext(Unit.Default);
            return;
        }
        Fail(StoppedText);
    }

    /// <summary>What a run stopped by the user says.</summary>
    internal const string StoppedText = "You stopped it, so nothing went back to the session.";
}

/// <summary>The runs on tasks' pages (see the header), the newest last. On the UI thread only.</summary>
internal sealed class PageRuns
{
    /// <summary>The app's one store: every page and ClaudeTaskActions share it.</summary>
    public static PageRuns Shared { get; } = new();

    readonly List<PageRun> runs = [];
    readonly Subject<Guid> changed = new();

    /// <summary>A task's runs on its page, oldest first.</summary>
    public IReadOnlyList<PageRun> Of(Guid task) => runs.Where(r => r.Task == task).ToList();

    /// <summary>The task whose list of runs changed: one started, or one was closed.</summary>
    public IObservable<Guid> Changed => changed;

    /// <summary>A new run of <paramref name="run"/> on the task's page. An ended run of the same command makes room for it.</summary>
    public PageRun Start(Guid task, CommandToRun run)
    {
        runs.RemoveAll(r => r.Task == task && !r.Running && r.Run.Command == run.Command);
        var started = new PageRun(task, run);
        runs.Add(started);
        // A CLEAN END CLOSES ITSELF (Deskbar task 0c30019d). Petre, on the merge loop's "Exit 0" block: "close this
        // automatically as soon as it finishes, it's already in the results". A run that exits 0 with its output sent
        // on (to the session as the reply, or to the assistant) has nothing left to show that the chat does not already
        // hold, so its block leaves the page the moment it ends. What stays for a × is what the chat cannot show: a
        // nonzero exit, a run that did not finish or was stopped, and a private run, whose output went nowhere else.
        started.Changed.Where(_ => started is { ExitCode: 0, Run.Private: false }).Take(1).Subscribe(_ => Close(started));
        changed.OnNext(task);
        return started;
    }

    /// <summary>Takes an ended run off the page (its ×). A run still going stays: Stop it first.</summary>
    public void Close(PageRun run)
    {
        if (run.Running || !runs.Remove(run)) return;
        changed.OnNext(run.Task);
    }
}
