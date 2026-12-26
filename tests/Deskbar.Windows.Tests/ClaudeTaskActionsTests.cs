using System.Reactive.Subjects;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;

namespace Deskbar.Windows.Tests;

// What a click on a task does with its Claude sessions (ClaudeTaskActions, Task 9; design
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md, "Where the clicks are", "Choosing the folder",
// "The window on a session"). Over the shared two-workspace harness (GEPHA in front, Sparrow beside it), a real
// TaskService, and seams that RECORD instead of acting: no test starts `claude`, `wt` or a terminal, and a window "on a
// session" is a made-up WindowsTerminal window handed to the stub monitor.
public class ClaudeTaskActionsTests
{
    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    const string SessionId = "884c127f-9633-40eb-bed7-593800bca40f";
    const string Folder = @"C:\repos\Deskbar";

    sealed class Rig : IDisposable
    {
        public Harness Harness { get; } = Harness.Build();
        public TaskService Tasks { get; } = new(new MemoryStore(), () => new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero));
        public TestScheduler Clock { get; } = new();
        public ReplaySubject<IReadOnlyCollection<ClaudeAgent>> Live { get; } = new(1);

        public List<ProgramLaunch> Launches { get; } = [];
        public List<ConsoleLaunch> Consoles { get; } = [];
        // Whether wt.exe is installed; no on Windows Server 2022 (task abfe1db8).
        public bool HasTerminal { get; set; } = true;
        // "Run here"'s headless run on this PC (Deskbar task 385a564c, seams.RunHeadless): each request is recorded and
        // answered by the pieces a test pushes into Pieces.
        public List<Deskbar.Hosting.HostedRunRequest> HeadlessRuns { get; } = [];
        public Subject<Deskbar.Hosting.HostedRunPiece> Pieces { get; } = new();
        // A hosted session's command (seams.RunHosted, Deskbar-reports #129): each mirror the run was handed, and the run's
        // answer, which never comes (a test drives the mirror instead).
        public List<RunMirror> HostedRuns { get; } = [];
        public List<WindowHandle> BroughtForward { get; } = [];
        public List<(Guid Task, string Session)> Resumes { get; } = [];
        public List<(string Title, string Folder)> Starts { get; } = [];
        // The starts that went past the cap (seams.StartUncapped, a click's): a start missing here was capped, so it waits
        // in ClaudeSessions' queue for the pace (task 6ea4e6fb tells the two apart).
        public List<string> UncappedStarts { get; } = [];

        // The model each start was given (task e52e33cb): none unless the caller named one.
        public List<Maybe<string>> Models { get; } = [];
        public List<string> Asked { get; } = [];
        public List<string> Told { get; } = [];
        // The tasks shown in the panel because the usage reserve's No kept an add box's task unstarted (task b120db86,
        // ShowHeldTask), by task, and how many starts had been asked of Claude by then. Since task bb7c200c a start that
        // goes shows nothing, so outside that No this stays empty.
        public List<(Guid Task, int StartsBefore)> TaskWindows { get; } = [];

        // The windows the open-in-window start opened (task 567c28f9, OpenTaskWindow), by task, and how many starts had
        // been asked of Claude by then.
        public List<(Guid Task, int StartsBefore)> OpenedWindows { get; } = [];
        // The usage reserve's question (task 7b445bda, GoPastReserve): each act asked about, and Petre's answer (yes by
        // default, as outside the reserve).
        public List<OwnWork> ReserveAsked { get; } = [];
        public bool PastReserve { get; set; } = true;
        public List<string> Forgotten { get; } = [];
        // `claude stop <short id>` calls, for "Stop Claude and close" (task 37cd7081), and what each answers.
        public List<string> Stopped { get; } = [];
        // The End seam (Deskbar-reports #95): each session asked to end is recorded, and answered by EndAnswer, which starts
        // every end unless a test refuses one; a refusal comes back as an already finished, failed task, as ClaudeSessions
        // answers a hosted end its server cannot take.
        public List<string> Ended { get; } = [];
        public Func<TaskSession, Result<string>> EndAnswer { get; set; } = session => Result.Success($"Session {session.Id[..8]} ended");
        public Func<string, Result> StopAnswer { get; set; } = _ => Result.Success();
        // The Stop button's seam (task e58a63c4, ClaudeSessions.StopTurn): each turn stopped, by session id and short id.
        public List<(string Session, string ShortId)> TurnsStopped { get; } = [];
        public Func<string, Result> StopTurnAnswer { get; set; } = _ => Result.Success();
        // The Compact button's seam (task 3cd6deba, ClaudeSessions.CompactSession): each call's session id and the short id given
        // (none for an ended session), and what it answers.
        public List<string> Compacted { get; } = [];
        public Func<Result<SessionCompaction>> CompactAnswer { get; set; } = () => Result.Success(new SessionCompaction(Maybe.From((Before: 180_000L, After: 12_000L)), true));
        // The Clear button's seam (ClaudeSessions.StopTaskSessions): each call's task id, and what it answers.
        public List<Guid> TaskStops { get; } = [];
        public Func<Result> TaskStopAnswer { get; set; } = () => Result.Success();
        public Func<ProgramLaunch, Result<int?>> LaunchAnswer { get; set; } = _ => Result.Success<int?>(4321);

        public Func<TaskSession, Result<ClaudeAgent>> ResumeAnswer { get; set; } = s => Agent(s.Id, background: true);
        public Func<string, Result<string>> StartAnswer { get; set; } = _ => Result.Success(SessionId);
        public bool Confirms { get; set; }
        public bool TrustsTerminal { get; set; }
        // The trust a clicked start writes first (task f77ad68c, seams.TrustFolder), and what it answers. Each trust and
        // each start a test records in Order, so it can tell which came first.
        public Func<string, Result> TrustAnswer { get; set; } = _ => Result.Success();
        public List<string> Order { get; } = [];
        // Whether claude.exe can be found (ClaudeLocator), and the answer to the install question when it cannot.
        public bool Installed { get; set; } = true;
        public bool Installs { get; set; }
        // The tools ToolLocator would call missing (task eb28fb28); none, a machine with everything, unless a test says.
        public IReadOnlyList<SetupTool> Missing { get; set; } = [];
        public Func<TaskSession, bool> Transcript { get; set; } = _ => true;
        // Where a hosted session's SSH terminal logs in (remote sessions step 7, seams.HostedAttach); the server unknown
        // unless a test gives one.
        public Func<TaskSession, Result<Deskbar.Core.Remote.SshAttachTarget>> HostedTarget { get; set; } =
            _ => Result.Failure<Deskbar.Core.Remote.SshAttachTarget>("not paired");
        // Whether the paired server's rows say a hosted session is busy (seams.HostedBusy); none is, unless a test says.
        public Func<string, bool> ServerBusy { get; set; } = _ => false;
        public bool CommentOnItsWay { get; set; }
        public bool TranscriptOver { get; set; } = true;
        public Maybe<nint> Editor { get; set; } = Maybe<nint>.None;
        // The console or terminal window an interactive session's process runs in (task 0045ddbf, seams.SessionWindow);
        // none unless a test gives one, and each agent asked about is recorded.
        public Maybe<WindowHandle> SessionConsole { get; set; } = Maybe<WindowHandle>.None;
        public List<ClaudeAgent> ConsoleAsked { get; } = [];
        public IReadOnlyList<string> EditorNames { get; set; } = [];
        // The skills Claude Code last listed per folder (task 3a872301); none for a folder never asked.
        public Func<string, Maybe<IReadOnlyList<string>>> Kept { get; set; } = _ => Maybe<IReadOnlyList<string>>.None;

        // The folder pick window (task 00a32cb6, seams.AskFolder): every pick shown is recorded, and answered by Pick, which
        // cancels unless a test says otherwise.
        public List<FolderPick> Picks { get; } = [];
        public Func<FolderPick, Maybe<string>> Pick { get; set; } = _ => Maybe<string>.None;

        public ClaudeTaskActions Actions { get; }

        // `background`: where the trust before a picked folder's start is written (task f77ad68c); at once unless a test
        // gives a scheduler of its own, to see that the start itself waits for the UI scheduler (Clock).
        public Rig(System.Reactive.Concurrency.IScheduler? background = null) =>
            Actions = new ClaudeTaskActions(Tasks, Harness.Manager, Live, new ClaudeTaskSeams(
                Start: (task, folder, model) =>
                {
                    Starts.Add((task.Title, folder));
                    Models.Add(model);
                    return System.Threading.Tasks.Task.FromResult(StartAnswer(folder));
                },
                Resume: (task, session, _) =>
                {
                    Resumes.Add((task, session.Id));
                    return System.Threading.Tasks.Task.FromResult(ResumeAnswer(session));
                },
                Launch: launch =>
                {
                    Launches.Add(launch);
                    return LaunchAnswer(launch);
                },
                EditorWindow: _ => Editor,
                BringForward: window =>
                {
                    BroughtForward.Add(window);
                    return Result.Success();
                },
                TranscriptExists: session => Transcript(session),
                EditorFolderNames: _ => EditorNames)
            {
                Confirm = question =>
                {
                    Asked.Add(question);
                    return Confirms;
                },
                OfferTrustTerminal = message =>
                {
                    Asked.Add(message);
                    return TrustsTerminal;
                },
                OfferInstall = message =>
                {
                    Asked.Add(message);
                    return Installs;
                },
                ClaudeInstalled = () => Installed,
                // The workspace's hidden folders as the App reads them (task 00a32cb6): the pick window's ticks change
                // them, and the next pick must leave them out.
                HiddenFolders = workspace => workspace
                    .Bind(id => Harness.Manager.State.Workspaces.TryFirst(w => w.Id == id))
                    .Map(w => (IReadOnlyCollection<string>)w.HiddenFolders)
                    .GetValueOrDefault([]),
                AskFolder = pick =>
                {
                    Picks.Add(pick);
                    return Pick(pick);
                },
                MissingTools = () => Missing,
                SkillsKept = folder => Kept(folder),
                Tell = Told.Add,
                ShowHeldTask = id => TaskWindows.Add((id, Starts.Count)),
                OpenTaskWindow = id => OpenedWindows.Add((id, Starts.Count)),
                EndSession = (_, session) =>
                {
                    Ended.Add(session.Id);
                    return System.Threading.Tasks.Task.FromResult(EndAnswer(session));
                },
                StartUncapped = (task, folder, model) =>
                {
                    Starts.Add((task.Title, folder));
                    UncappedStarts.Add(task.Title);
                    Models.Add(model);
                    return System.Threading.Tasks.Task.FromResult(StartAnswer(folder));
                },
                GoPastReserve = (_, work) =>
                {
                    ReserveAsked.Add(work);
                    return PastReserve;
                },
                Forget = Forgotten.Add,
                Stop = shortId =>
                {
                    Stopped.Add(shortId);
                    return System.Threading.Tasks.Task.FromResult(StopAnswer(shortId));
                },
                StopTurn = (_, session, shortId) =>
                {
                    TurnsStopped.Add((session.Id, shortId));
                    return System.Threading.Tasks.Task.FromResult(StopTurnAnswer(shortId));
                },
                Compact = (_, session) =>
                {
                    Compacted.Add(session.Id);
                    return System.Threading.Tasks.Task.FromResult(CompactAnswer());
                },
                StopTaskSessions = taskId =>
                {
                    TaskStops.Add(taskId);
                    return System.Threading.Tasks.Task.FromResult(TaskStopAnswer());
                },
                HasWindowsTerminal = () => HasTerminal,
                SessionWindow = agent =>
                {
                    ConsoleAsked.Add(agent);
                    return SessionConsole;
                },
                // The trust runs where it is told to; at once here, so a test sees it without a thread pool.
                Background = background ?? System.Reactive.Concurrency.Scheduler.Immediate,
                TrustFolder = folder =>
                {
                    Order.Add($"trust {folder}");
                    return TrustAnswer(folder);
                },
                OpenConsole = console =>
                {
                    Consoles.Add(console);
                    return Result.Success<int?>(5432);
                },
                HostedAttach = session => HostedTarget(session),
                RunHeadless = request =>
                {
                    HeadlessRuns.Add(request);
                    return Pieces;
                },
                RunHosted = (_, _, _, mirror) =>
                {
                    HostedRuns.Add(mirror);
                    return Result.Success(System.Reactive.Linq.Observable.Never<string>());
                },
                HostedBusy = id => ServerBusy(id),
                TranscriptTurnOver = _ => TranscriptOver,
                HostedCommentOnItsWay = _ => CommentOnItsWay,
                Home = () => Home,
            }, Clock);

        public const string Home = @"C:\Users\me";

        // A Claude task on Sparrow whose one session runs on the paired server (TaskSession.Host).
        public TaskItem HostedTask(string title = "Fix the bar") =>
            Tasks.Create(title, Sparrow, new TaskSession(SessionId, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None) { Host = Server }).Value;

        public static readonly Guid Server = Guid.Parse("0d9a3c5e-1111-4222-8333-944455556666");

        public Guid Gepha => Harness.Manager.State.Workspaces.Single(w => w.Name == "GEPHA").Id;
        public Guid Sparrow => Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Id;
        public Guid SparrowDesktop => Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").DesktopId!.Value;

        public TaskItem TaskOf(Guid id) => Tasks.Board.Tasks.Single(t => t.Id == id);

        // A Claude task on Sparrow with one session in Folder.
        public TaskItem ClaudeTask(string title = "Fix the bar", string session = SessionId) =>
            Tasks.Create(title, Sparrow, new TaskSession(session, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;

        public void Listed(params ClaudeAgent[] agents) => Live.OnNext(agents);

        // A list whose busy rows count as working (the Stop button, task e58a63c4): ClaudeActivity trusts a busy flag only
        // once the grace has passed since the session was first listed, and this clock starts at zero.
        public void ListedWorking(params ClaudeAgent[] agents)
        {
            Clock.AdvanceBy(ClaudeActivity.Grace.Ticks);
            Listed(agents);
        }

        // The window wt opens on a session, as the window monitor reports it.
        public WindowInfo TerminalWindow(string title)
        {
            var window = new WindowInfo(new WindowHandle(0x7070), 70, "WindowsTerminal", @"C:\Program Files\WindowsApps\WindowsTerminal.exe", title, null);
            Harness.Desktops.Placements[window.Handle] = SparrowDesktop;
            Harness.Monitor.Pump.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
            return window;
        }

        // The answers of `claude` arrive on the scheduler (the UI thread in the app).
        public void Settle() => Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        public void Dispose() => Actions.Dispose();
    }

    static ClaudeAgent Agent(string id, bool background, bool busy = false) =>
        new(id, background ? Maybe.From(id[..8]) : Maybe<string>.None, Folder, background, busy, "");

    // Task 94b4a204 (67585e3c folded in): a session resumed or started since the last `claude agents` read is missing from
    // it for up to 15 seconds, and the page said "Session ended" (and its header "Claude is idle") under a session already
    // working. A turn its hooks saw begin after that read counts as working at once, for the header's count and for the
    // session lines, with a redraw pulse; the next list that still lacks it, a poll later, takes the claim back.
    [Fact]
    public void A_turn_the_hooks_saw_begin_since_the_last_list_is_working_before_the_list_shows_it()
    {
        using var rig = new Rig();
        // The rig's TaskService clock reads 2026-11-23 09:00 (its prompt times); the scheduler is brought just before it,
        // so the list's time and the prompt's compare as they do in the app, where both are the wall clock.
        rig.Clock.AdvanceTo(new DateTimeOffset(2026, 11, 23, 8, 59, 55, TimeSpan.Zero).UtcTicks);
        var task = rig.ClaudeTask();
        rig.Listed();
        Assert.Equal(0, rig.Actions.WorkingCount(rig.TaskOf(task.Id)));
        Assert.Equal(SessionState.Ended, rig.Actions.SessionsOf(rig.TaskOf(task.Id)).Single().State);
        var redraws = 0;
        using var counting = rig.Actions.Changed.Subscribe(_ => redraws++);

        rig.Tasks.TurnStarted(SessionId);
        rig.Settle();

        Assert.Equal(1, redraws);
        Assert.Equal(1, rig.Actions.WorkingCount(rig.TaskOf(task.Id)));
        Assert.Equal(SessionState.Working, rig.Actions.SessionsOf(rig.TaskOf(task.Id)).Single().State);

        // A list read more than a poll after the prompt, still without the session: the list's word stands again.
        rig.Clock.AdvanceBy(TimeSpan.FromSeconds(20).Ticks);
        rig.Listed();

        Assert.Equal(0, rig.Actions.WorkingCount(rig.TaskOf(task.Id)));
        Assert.Equal(SessionState.Ended, rig.Actions.SessionsOf(rig.TaskOf(task.Id)).Single().State);
    }

    // Deskbar task c19e78c1: a session on the paired server is never in this PC's list, so by the list alone its task sat
    // under Idle in the tasks panel while its page, by the server's rows, said Working. The count goes by the same rows.
    [Fact]
    public void A_hosted_session_the_server_calls_busy_is_working_though_this_PCs_list_lacks_it()
    {
        using var rig = new Rig();
        var task = rig.HostedTask();
        rig.Listed();
        Assert.Equal(0, rig.Actions.WorkingCount(rig.TaskOf(task.Id)));

        rig.ServerBusy = id => id == SessionId;

        Assert.Equal(1, rig.Actions.WorkingCount(rig.TaskOf(task.Id)));
        Assert.Equal(SessionState.Working, rig.Actions.SessionsOf(rig.TaskOf(task.Id)).Single().State);
    }

    // Spec, "Where the clicks are": a running background session is shown by a terminal attached to it, on the task's
    // workspace. The workspace switch comes first, and the window is expected there through StartIn by Windows
    // Terminal's process name, since wt hands the window to WindowsTerminal.
    [Fact]
    public void Going_to_a_task_with_a_listed_background_session_opens_an_attach_window_on_its_workspace()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));

        Assert.True(rig.Actions.Go(task).IsSuccess);

        Assert.Equal(rig.SparrowDesktop, rig.Harness.Desktops.CurrentId);
        var launch = Assert.Single(rig.Launches);
        Assert.Equal(ClaudeStart.AttachWindow("884c127f", Folder, ClaudeStart.AttachTitle("Fix the bar", task.Id)), launch, LaunchComparer.Instance);
        Assert.True(rig.Harness.Manager.AwaitsAny("WindowsTerminal"));
        Assert.Empty(rig.Resumes);
    }

    // Only one window can be attached to a session: a second `claude attach` takes the session over and the first
    // window closes by itself (Task 1 note). So going again brings the open window forward, found by its title; and a
    // click while wt is still opening the first window launches nothing.
    [Fact]
    public void Going_again_brings_the_open_window_forward_instead()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));
        rig.Actions.Go(task);

        // Before the window shows: still on its way, nothing more.
        rig.Actions.Go(task);
        Assert.Single(rig.Launches);
        Assert.Empty(rig.BroughtForward);

        var window = rig.TerminalWindow(ClaudeStart.AttachTitle("Fix the bar", task.Id));
        rig.Actions.Go(task);

        Assert.Single(rig.Launches);
        Assert.Equal([window.Handle], rig.BroughtForward);
    }

    // Task abfe1db8: Windows Server 2022 has no Windows Terminal, and "Could not start wt.exe" left every click without a
    // window. Without wt.exe the window is a console of claude.exe's own, titled as the terminal's would be, expected on
    // the task's workspace by claude's process name (a classic console window reports its client as its owner).
    [Fact]
    public void Without_windows_terminal_the_attach_window_is_a_console_on_its_workspace()
    {
        using var rig = new Rig { HasTerminal = false };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));

        Assert.True(rig.Actions.Go(task).IsSuccess);

        Assert.Empty(rig.Launches);
        var console = Assert.Single(rig.Consoles);
        Assert.Equal(["attach", "884c127f"], console.Arguments);
        Assert.Equal(Folder, console.WorkingDirectory);
        Assert.Equal(ClaudeStart.AttachTitle("Fix the bar", task.Id), console.Title.GetValueOrDefault());
        Assert.True(rig.Harness.Manager.AwaitsAny("claude"));
        Assert.False(rig.Harness.Manager.AwaitsAny("WindowsTerminal"));
    }

    // The console window is found again by its title like the terminal's, so a second click brings it forward instead of
    // a second attach taking the session from it; and the task counts as having a window while it is open.
    [Fact]
    public void Without_windows_terminal_going_again_brings_the_console_forward()
    {
        using var rig = new Rig { HasTerminal = false };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));
        rig.Actions.Go(task);

        var window = new WindowInfo(new WindowHandle(0x7171), 71, "claude", @"C:\Users\me\.local\bin\claude.exe", ClaudeStart.AttachTitle("Fix the bar", task.Id), null);
        rig.Harness.Desktops.Placements[window.Handle] = rig.SparrowDesktop;
        rig.Harness.Monitor.Pump.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
        rig.Actions.Go(task);

        Assert.Single(rig.Consoles);
        Assert.Equal([window.Handle], rig.BroughtForward);
        Assert.True(ClaudeTaskActions.HasWindow(rig.Harness.Manager, task));
    }

    // Task 4846fde1 (Petre: "active claude terminal window should highlight the current task in deskbar"): the window
    // Deskbar opened on a task's session names that task, found by the same title Attach finds it by, whether Windows
    // Terminal's or the console window where there is none. Any other window names no task.
    [Fact]
    public void A_session_window_names_its_task()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.ClaudeTask("Another task", "11111111-2222-3333-4444-555555555555");
        var window = rig.TerminalWindow(ClaudeStart.AttachTitle("Fix the bar", task.Id));

        Assert.Equal(task.Id, rig.Actions.TaskOfWindow(window.Handle).GetValueOrDefault());

        var plain = new WindowInfo(new WindowHandle(0x7272), 72, "WindowsTerminal", @"C:\Program Files\WindowsApps\WindowsTerminal.exe", "Fix the bar", null);
        rig.Harness.Desktops.Placements[plain.Handle] = rig.SparrowDesktop;
        rig.Harness.Monitor.Pump.OnNext(new WindowEvent(WindowEventKind.Appeared, plain));
        Assert.True(rig.Actions.TaskOfWindow(plain.Handle).HasNoValue);
        Assert.True(rig.Actions.TaskOfWindow(new WindowHandle(0x9999)).HasNoValue);

        using var console = new Rig { HasTerminal = false };
        var onConsole = console.ClaudeTask();
        var claudeWindow = new WindowInfo(new WindowHandle(0x7171), 71, "claude", @"C:\Users\me\.local\bin\claude.exe", ClaudeStart.AttachTitle("Fix the bar", onConsole.Id), null);
        console.Harness.Desktops.Placements[claudeWindow.Handle] = console.SparrowDesktop;
        console.Harness.Monitor.Pump.OnNext(new WindowEvent(WindowEventKind.Appeared, claudeWindow));
        Assert.Equal(onConsole.Id, console.Actions.TaskOfWindow(claudeWindow.Handle).GetValueOrDefault());
    }

    // A closed task's window names nothing (a closed task is never selected, TaskSelection.KeepOnly). A window an older
    // build opened carries no id, only "<title> · Claude", so two open tasks whose titles give that window title can both
    // claim it: the one with a session, and with both or neither, no answer rather than a guess that would highlight the
    // wrong line.
    [Fact]
    public void An_older_window_names_no_task_when_the_title_is_ambiguous_or_closed()
    {
        using var rig = new Rig();
        var first = rig.ClaudeTask();
        var window = rig.TerminalWindow("Fix the bar · Claude");

        var note = rig.Tasks.AddNote("Fix the bar", rig.Sparrow).Value;
        Assert.Equal(first.Id, rig.Actions.TaskOfWindow(window.Handle).GetValueOrDefault());

        var second = rig.ClaudeTask(session: "11111111-2222-3333-4444-555555555555");
        Assert.True(rig.Actions.TaskOfWindow(window.Handle).HasNoValue);

        Assert.True(rig.Tasks.Close(first.Id, stoppingClaude: true).IsSuccess);
        Assert.Equal(second.Id, rig.Actions.TaskOfWindow(window.Handle).GetValueOrDefault());

        Assert.True(rig.Tasks.Close(second.Id, stoppingClaude: true).IsSuccess);
        Assert.Equal(note.Id, rig.Actions.TaskOfWindow(window.Handle).GetValueOrDefault());
    }

    // Task 8d3cb8a2 (Petre: "don't we have unique task ids?"): a window keeps the title it opened with, and a session
    // renames its task seconds after a clicked start opened that window (PR 829's first message asks it to). Found by the
    // task's current title, the window was lost: Open Claude attached a second window (which closes the first), the task
    // no longer lit up with its terminal in front, and HasWindow and WindowInFront stopped guarding it. Found by the
    // task's id in its title, the window is the task's whatever the task is called now. A window titled for another
    // task's id is never this task's, even when the words agree.
    [Fact]
    public void A_renamed_task_still_finds_the_window_opened_under_its_old_title()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask("a long dictated request about the bar and why it blinks when windows switch");
        rig.Listed(Agent(SessionId, background: true));
        rig.Actions.Go(task);
        var opened = Assert.Single(rig.Launches);
        Assert.Equal(ClaudeStart.AttachWindow("884c127f", Folder, ClaudeStart.AttachTitle(task.Title, task.Id)), opened, LaunchComparer.Instance);
        var window = rig.TerminalWindow(ClaudeStart.AttachTitle(task.Title, task.Id));

        Assert.True(rig.Tasks.Rename(task.Id, "Bar blink").IsSuccess);
        var renamed = rig.TaskOf(task.Id);

        Assert.True(ClaudeTaskActions.HasWindow(rig.Harness.Manager, renamed));
        Assert.True(ClaudeTaskActions.WindowInFront(rig.Harness.Manager, renamed, window.Handle));
        Assert.Equal(task.Id, rig.Actions.TaskOfWindow(window.Handle).GetValueOrDefault());
        rig.Actions.Go(renamed);
        Assert.Single(rig.Launches);
        Assert.Equal([window.Handle], rig.BroughtForward);

        var other = rig.ClaudeTask("Bar blink", "11111111-2222-3333-4444-555555555555");
        Assert.False(ClaudeTaskActions.HasWindow(rig.Harness.Manager, other));
        Assert.Equal(task.Id, rig.Actions.TaskOfWindow(window.Handle).GetValueOrDefault());
    }

    // The old-title fallback never takes the manager's window: a task titled exactly "Deskbar manager" gives that window's
    // title, and would otherwise keep its session alive while the manager's window is open and select itself with it.
    [Fact]
    public void A_task_named_like_the_manager_never_takes_the_managers_window()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask(ManagerSession.Name);
        var manager = rig.TerminalWindow(ManagerSession.WindowTitle);

        Assert.False(ClaudeTaskActions.HasWindow(rig.Harness.Manager, task));
        Assert.True(rig.Actions.TaskOfWindow(manager.Handle).HasNoValue);
    }

    // Remote sessions step 7 (task 44c1afef): Open Claude on a session the paired server runs opens a terminal HERE that
    // attaches to it over SSH, titled for the task like a local attach, and nothing is resumed on this PC (a resume would
    // start a copy). A second click while that window is open brings it forward instead of attaching twice.
    [Fact]
    public void Going_to_a_task_whose_session_runs_on_the_server_opens_an_ssh_terminal_on_it()
    {
        using var rig = new Rig();
        var target = new Deskbar.Core.Remote.SshAttachTarget("10.0.0.5", Maybe.From(@"corp\me"), @"C:\Users\me\.local\bin\claude.exe", "884c127f", Deskbar.Core.Remote.HostOs.Windows);
        rig.HostedTarget = _ => target;
        var task = rig.HostedTask();
        rig.Listed();

        Assert.True(rig.Actions.CanOpen(task));
        Assert.True(rig.Actions.Go(task).IsSuccess);
        rig.Settle();

        var title = ClaudeStart.AttachTitle("Fix the bar", task.Id);
        Assert.Empty(rig.Resumes);
        Assert.Equal(Deskbar.Core.Remote.SshAttach.Window(target, title, Rig.Home), Assert.Single(rig.Launches), LaunchComparer.Instance);

        var window = rig.TerminalWindow(title);
        Assert.True(rig.Actions.Go(rig.TaskOf(task.Id)).IsSuccess);
        Assert.Single(rig.Launches);
        Assert.Equal([window.Handle], rig.BroughtForward);
    }

    // A hosted session Deskbar cannot attach to (its server unpaired, or its rows no longer list it running) is not offered,
    // and a click that lands anyway says why instead of doing nothing.
    [Fact]
    public void A_hosted_session_that_cannot_be_reached_is_not_offered_and_a_click_says_why()
    {
        using var rig = new Rig();
        var task = rig.HostedTask();
        rig.Listed();

        Assert.False(rig.Actions.CanOpen(task));
        rig.Actions.OpenSession(task, SessionId);
        rig.Settle();

        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Resumes);
        Assert.Contains(rig.Told, t => t.Contains("not paired"));
    }

    // Spec: an ended session is resumed in its folder, then a window opens on it. ClaudeSessions.ResumeNow does the
    // resume under the keeper's guards; the window opens with the short id the list gives once it shows the session.
    // A session whose transcript is gone is expired: nothing is resumed and nothing opens.
    [Fact]
    public void Going_to_a_task_with_an_ended_session_resumes_then_attaches()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.Go(task).IsSuccess);
        rig.Settle();

        Assert.Equal([(task.Id, SessionId)], rig.Resumes);
        Assert.Equal(ClaudeStart.AttachWindow("884c127f", Folder, ClaudeStart.AttachTitle("Fix the bar", task.Id)), Assert.Single(rig.Launches), LaunchComparer.Instance);

        using var expired = new Rig { Transcript = _ => false };
        var old = expired.ClaudeTask("Old one");
        expired.Listed();
        Assert.True(expired.Actions.Go(old).IsSuccess);
        expired.Settle();
        Assert.Empty(expired.Resumes);
        Assert.Empty(expired.Launches);
    }

    // Task 7e59e27c: Claude Code goes on listing a background session whose process has ended, with no pid. A window's
    // `claude attach` on such a row has Claude Code wake the session itself, beside whatever Deskbar is doing to it (that
    // morning, taking Petre's comment to it, compaction first), and the window printed "Couldn't wake ... this session is
    // running in another terminal". So such a row goes the ended session's way: Deskbar resumes it (ClaudeSessions.ResumeNow,
    // which joins a wake under way), and the window opens only on the running session that hands back.
    [Fact]
    public void Going_to_a_task_whose_session_is_listed_without_a_process_resumes_it_before_attaching()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true) with { HasProcess = false });

        Assert.True(rig.Actions.Go(task).IsSuccess);
        Assert.Empty(rig.Launches);
        rig.Settle();

        Assert.Equal([(task.Id, SessionId)], rig.Resumes);
        // The window's title carries the task's id (ClaudeStart.AttachTitle), as the attach test above has it.
        Assert.Equal(ClaudeStart.AttachWindow("884c127f", Folder, ClaudeStart.AttachTitle("Fix the bar", task.Id)), Assert.Single(rig.Launches), LaunchComparer.Instance);
    }

    // Task 6a57f59b: CanOpen answers what Go would do, so a line offers Open Claude only where the click opens something.
    // A listed session opens, an ended one with its transcript resumes, and with no list at all the editor is tried. An
    // ended session that cannot be resumed (the App's seam also says no once its worktree is gone) and a task with no
    // session at all have nothing to open.
    [Fact]
    public void Can_open_only_a_session_the_click_can_reach()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        Assert.True(rig.Actions.CanOpen(task));
        rig.Listed(Agent(SessionId, background: true));
        Assert.True(rig.Actions.CanOpen(task));
        rig.Listed();
        Assert.True(rig.Actions.CanOpen(task));

        rig.Transcript = _ => false;
        Assert.False(rig.Actions.CanOpen(task));
        // Listed, it opens whatever the disk says: the list is what Go goes by first.
        rig.Listed(Agent(SessionId, background: true));
        Assert.True(rig.Actions.CanOpen(task));

        var note = rig.Tasks.AddNote("Dishwasher tablets", rig.Sparrow).Value;
        Assert.False(rig.Actions.CanOpen(note));
    }

    // Task 6ce93d20 (Deskbar-reports #30, "i can't start a session that has vscode origins"): a task Claude runs on in
    // VS Code also holds an older session that Claude Code still lists with no process, joined later, so the plain order
    // goes to that one. With nothing of it to resume, Open Claude had nothing to open and the page offered Start, which
    // asked about the session running in VS Code. Now the click passes over it: VS Code's window comes forward, nothing
    // is resumed or launched. While that session CAN be resumed it keeps the click (review: the session that asked
    // keeps it, SessionRank), as before.
    [Fact]
    public void Going_to_a_task_running_in_vs_code_passes_over_a_session_that_cannot_come_back()
    {
        const string ended = "22222222-3333-4444-5555-666666666666";
        foreach (var resumable in new[] { false, true })
        {
            using var rig = new Rig { Editor = Maybe.From((nint)0x77), Transcript = s => resumable || s.Id != ended };
            var task = rig.ClaudeTask();
            Assert.True(rig.Tasks.Join(task.Id, new TaskSession(ended, Folder, DateTimeOffset.UnixEpoch.AddMinutes(5), Maybe<DateTimeOffset>.None)).IsSuccess);
            task = rig.TaskOf(task.Id);
            Assert.Equal(ended, TaskViews.SessionToGoTo(task).Value.Id);
            rig.Listed(Agent(SessionId, background: false) with { Pid = 4242 }, Agent(ended, background: true) with { HasProcess = false });

            Assert.True(rig.Actions.CanOpen(task));
            Assert.True(rig.Actions.Go(task).IsSuccess);
            rig.Settle();

            if (resumable)
                Assert.Equal([(task.Id, ended)], rig.Resumes);
            else
            {
                Assert.Equal([new WindowHandle(0x77)], rig.BroughtForward);
                Assert.Empty(rig.Resumes);
                Assert.Empty(rig.Launches);
            }
        }
    }

    // Task 6ce93d20, review: Start's "already has a Claude session running" question is asked only when a process runs
    // one of the task's sessions. A row Claude Code goes on listing after its process ended runs nothing.
    [Fact]
    public void Starting_beside_a_session_with_no_process_does_not_ask() => StaThread.Run(() =>
    {
        using var rig = new Rig { Transcript = _ => false };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true) with { HasProcess = false });
        Assert.False(rig.Actions.CanOpen(task));

        rig.StartAnswer = _ => Result.Success("6785e6b5-0d8f-4a51-9a3e-1c2b3d4e5f60");
        rig.Actions.Offer(task.Id);
        rig.Settle();

        Assert.Empty(rig.Asked);
        Assert.Equal([("Fix the bar", Folder)], rig.Starts);
    });

    // A session someone is sitting in (VS Code, a terminal) cannot be attached to: its editor window comes forward, as
    // the bar's icon finds it. With no list at all ("cannot tell") nothing is resumed or attached, the editor is all.
    [Fact]
    public void Going_to_a_task_whose_session_is_interactive_goes_to_its_editor_window_as_before()
    {
        using var rig = new Rig { Editor = Maybe.From((nint)0x77) };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: false));

        Assert.True(rig.Actions.Go(task).IsSuccess);

        Assert.Equal(rig.SparrowDesktop, rig.Harness.Desktops.CurrentId);
        Assert.Equal([new WindowHandle(0x77)], rig.BroughtForward);
        Assert.Empty(rig.Launches);

        using var unknown = new Rig { Editor = Maybe.From((nint)0x78) };
        var other = unknown.ClaudeTask();
        Assert.True(unknown.Actions.Go(other).IsSuccess);
        unknown.Settle();
        Assert.Equal([new WindowHandle(0x78)], unknown.BroughtForward);
        Assert.Empty(unknown.Resumes);
        Assert.Empty(unknown.Launches);
    }

    // Task 0045ddbf (Deskbar-reports #18, "terminal isn't even opening from the task"): an interactive session in a
    // console window has no editor window, so Open Claude did nothing. The window its process runs in comes forward now,
    // ahead of the editor window of its folder.
    [Fact]
    public void Going_to_an_interactive_session_in_a_console_brings_the_console_forward()
    {
        using var rig = new Rig { Editor = Maybe.From((nint)0x77), SessionConsole = new WindowHandle(0x55) };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: false) with { Pid = 4242 });

        Assert.True(rig.Actions.Go(task).IsSuccess);

        Assert.Equal([new WindowHandle(0x55)], rig.BroughtForward);
        Assert.Equal(4242, rig.ConsoleAsked.Single().Pid.GetValueOrDefault());
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
        Assert.Empty(rig.TaskOf(task.Id).Comments);
    }

    // Task 0045ddbf: when neither the session's own window nor an editor window on its folder can be found, the click
    // says so in the task's thread instead of doing nothing. With no list at all nothing is said (review finding 2):
    // Deskbar cannot tell the session is interactive, and with Claude tasks turned off a line is not wanted.
    [Fact]
    public void Going_to_an_interactive_session_with_no_window_says_why_in_the_thread()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: false) with { Pid = 4242 });

        Assert.True(rig.Actions.Go(task).IsSuccess);

        Assert.Empty(rig.BroughtForward);
        Assert.Empty(rig.Launches);
        var said = Assert.Single(rig.TaskOf(task.Id).Comments);
        Assert.Contains("found no window", said.Markdown);
        Assert.Contains(Folder, said.Markdown);

        using var unknown = new Rig();
        var other = unknown.ClaudeTask();
        Assert.True(unknown.Actions.Go(other).IsSuccess);
        Assert.Empty(unknown.TaskOf(other.Id).Comments);
        Assert.Empty(unknown.ConsoleAsked);
    }

    // Task 0045ddbf, review finding 3: a session's or the manager's `task go` (PipeGo) is not his click, so what it could
    // not open goes to the trace, never into the task's thread.
    [Fact]
    public void A_pipe_go_that_finds_no_window_writes_nothing_in_the_thread()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: false) with { Pid = 4242 });

        Assert.True(rig.Actions.Go(task, WakeReason.PipeGo).IsSuccess);

        Assert.Empty(rig.BroughtForward);
        Assert.Empty(rig.TaskOf(task.Id).Comments);

        using var expired = new Rig { Transcript = _ => false };
        var gone = expired.ClaudeTask();
        expired.Listed();
        Assert.True(expired.Actions.Go(gone, WakeReason.PipeGo).IsSuccess);
        Assert.Empty(expired.TaskOf(gone.Id).Comments);
    }

    // Task 0045ddbf: a double-click on a task whose session has ended for good (CanOpen keeps the menus from offering it)
    // says why in the thread rather than only in the trace.
    [Fact]
    public void Going_to_a_session_that_has_expired_says_why_in_the_thread()
    {
        using var rig = new Rig { Transcript = _ => false };
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.Go(task).IsSuccess);
        rig.Settle();

        Assert.Empty(rig.Resumes);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("no longer keeps it"));
    }

    // Spec: "A double-click never starts a session: a note is often an errand."
    [Fact]
    public void Going_to_a_note_without_sessions_only_switches_workspace()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Dishwasher tablets", rig.Sparrow).Value;
        rig.Listed();

        Assert.True(rig.Actions.Go(note).IsSuccess);
        rig.Settle();

        Assert.Equal(rig.SparrowDesktop, rig.Harness.Desktops.CurrentId);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Resumes);
        Assert.Empty(rig.Starts);
        Assert.Empty(rig.BroughtForward);
    }

    // Spec: "On a task with a running session it asks first, since a second session on one task is rarely meant." No
    // starts nothing; yes starts in the task's one folder (its latest session's repo), in the background: no terminal
    // is opened on the new session (task 4bbdcaf7, "just start it").
    [Fact]
    public void Starting_on_a_task_with_a_live_session_asks_first() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));

        rig.Actions.Offer(task.Id);
        Assert.Equal([ClaudeTaskActions.AnotherSessionQuestion], rig.Asked);
        Assert.Empty(rig.Starts);

        rig.Confirms = true;
        rig.StartAnswer = _ => Result.Success("6785e6b5-0d8f-4a51-9a3e-1c2b3d4e5f60");
        rig.Actions.Offer(task.Id);
        rig.Settle();

        Assert.Equal([("Fix the bar", Folder)], rig.Starts);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
    });

    // Spec, "Choosing the folder": a task with no sessions offers the repos its workspace knows (its tasks' sessions'
    // repos and its VS Code windows' folders, resolved through them), and several open the folder pick window (task 00a32cb6),
    // which ends with "Choose a folder…". A pick starts there.
    [Fact]
    public void Several_folders_open_the_pick_window() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        rig.Tasks.Create("A", rig.Sparrow, new TaskSession("s-a", @"C:\repos\Deskbar\.claude\worktrees\a", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.Tasks.Create("B", rig.Gepha, new TaskSession("s-b", @"E:\work\iam.ge", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.EditorNames = ["iam.ge"];
        var note = rig.Tasks.AddNote("Write the docs", rig.Sparrow).Value;
        rig.Listed();

        rig.Pick = pick => pick.Offered[0];
        rig.Actions.Offer(note.Id);

        var pick = Assert.Single(rig.Picks);
        Assert.Equal([@"C:\repos\Deskbar", @"E:\work\iam.ge"], pick.Offered);
        Assert.Equal("Write the docs", pick.TaskTitle);
        Assert.Empty(rig.Asked);
        // A pick is trusted first and started from the UI scheduler after it (task f77ad68c).
        rig.Settle();
        Assert.Equal([("Write the docs", @"C:\repos\Deskbar")], rig.Starts);
    });

    // Task 00a32cb6 (Petre: "choose folder dialog should be a proper window with the ability to uncheck what i don't want
    // to be offered in the future"). The pick window's boxes act on the task's workspace at once, while it stays open: an
    // untick hides the folder (Workspace.HiddenFolders), a tick offers it again, and the next pick lists it as hidden.
    // "Always start here" makes it the workspace's folder, and the window then answers with it, so the start goes there.
    [Fact]
    public void The_pick_windows_ticks_hide_and_offer_folders_on_the_workspace() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        rig.Tasks.Create("A", rig.Sparrow, new TaskSession("s-a", @"C:\repos\Deskbar\.claude\worktrees\a", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.Tasks.Create("B", rig.Gepha, new TaskSession("s-b", @"E:\work\iam.ge", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.EditorNames = ["iam.ge"];
        var note = rig.Tasks.AddNote("Write the docs", rig.Sparrow).Value;
        rig.Listed();
        IReadOnlyCollection<string> Hidden() => rig.Harness.Manager.State.Workspaces.Single(w => w.Id == rig.Sparrow).HiddenFolders;

        // Untick, tick again, untick: cancelled, so nothing starts, and the folder stays hidden.
        rig.Pick = pick =>
        {
            Assert.True(pick.CanForget);
            Assert.True(pick.Forget(@"E:\work\iam.ge").IsSuccess);
            Assert.Equal([@"E:\work\iam.ge"], Hidden());
            Assert.True(pick.Offer(@"E:\work\iam.ge").IsSuccess);
            Assert.Empty(Hidden());
            Assert.True(pick.Forget(@"E:\work\iam.ge").IsSuccess);
            return Maybe<string>.None;
        };
        rig.Actions.Offer(note.Id);
        rig.Settle();
        Assert.Empty(rig.Starts);
        Assert.Equal([@"E:\work\iam.ge"], Hidden());

        // The next pick no longer offers it, which leaves one folder: that one starts without a window.
        rig.Actions.Offer(note.Id);
        rig.Settle();
        Assert.Single(rig.Picks);
        Assert.Equal([("Write the docs", @"C:\repos\Deskbar")], rig.Starts);

        // With the folder offered again and a second note, "Always start here" stores it on the workspace and starts there.
        rig.Harness.Manager.ShowWorkspaceFolder(rig.Sparrow, @"E:\work\iam.ge");
        var second = rig.Tasks.AddNote("Second", rig.Sparrow).Value;
        rig.Pick = pick =>
        {
            Assert.Empty(pick.Hidden);
            Assert.True(pick.AlwaysHere(@"E:\work\iam.ge").IsSuccess);
            return @"E:\work\iam.ge";
        };
        rig.Actions.Offer(second.Id);
        rig.Settle();
        Assert.Equal(@"E:\work\iam.ge", rig.Harness.Manager.State.Workspaces.Single(w => w.Id == rig.Sparrow).Folder);
        Assert.Equal(("Second", @"E:\work\iam.ge"), rig.Starts.Last());
    });

    // Task 6a57f59b (Petre: "and it's waiting on me"): a task the keeper gave up on (its session could not be resumed)
    // waits on Petre with the give-up's question. A fresh session started on it answers that, so the task is back In
    // progress with no question. A question of the session's own is left alone by a start.
    [Fact]
    public void A_start_clears_the_keepers_give_up_and_nothing_else()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        Assert.True(rig.Tasks.Ask(task.Id, SessionKeeper.ResumeFailed).IsSuccess);

        Assert.True(rig.Actions.Start(rig.TaskOf(task.Id), Folder).IsSuccess);
        rig.Settle();
        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.InProgress, rig.TaskOf(task.Id).Status);
        Assert.False(rig.TaskOf(task.Id).Question.HasValue);

        var asked = rig.ClaudeTask("Merge it", "aaaaaaaa-0000-0000-0000-000000000001");
        Assert.True(rig.Tasks.Ask(asked.Id, "Merge PR 512").IsSuccess);
        Assert.True(rig.Actions.Start(rig.TaskOf(asked.Id), Folder).IsSuccess);
        rig.Settle();
        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, rig.TaskOf(asked.Id).Status);
        Assert.Equal("Merge PR 512", rig.TaskOf(asked.Id).Question.GetValueOrDefault());
    }

    // Deskbar task 9b507251: an untrusted folder is asked on the task (TrustQuestion), as Deskbar, with Claude's words in
    // the question and the two buttons; no message box, no terminal, no "Could not start" line besides the question.
    [Fact]
    public void An_untrusted_folder_asks_the_trust_question_on_the_task()
    {
        using var rig = new Rig { TrustsTerminal = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = folder => Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.");

        Assert.True(rig.Actions.Start(task, Folder).IsSuccess);
        rig.Settle();

        var asked = rig.TaskOf(task.Id);
        Assert.True(TrustQuestion.Asks(asked));
        Assert.Contains("Workspace not trusted", asked.Question.Value, StringComparison.Ordinal);
        Assert.Equal(Folder, TrustQuestion.FolderOf(asked).GetValueOrDefault());
        Assert.DoesNotContain(asked.Comments, c => c.Markdown.StartsWith("Could not start", StringComparison.Ordinal));
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Told);
        Assert.Empty(rig.Launches);
    }

    // Deskbar task 9b507251: Yes settles the question and starts the task again in the question's folder, writing its
    // trust first (the button is Petre's pick of that folder).
    [Fact]
    public void Yes_to_the_trust_question_trusts_the_folder_and_starts_again()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        var refused = true;
        rig.StartAnswer = folder =>
        {
            rig.Order.Add($"start {folder}");
            return refused
                ? Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.")
                : Result.Success(SessionId);
        };
        rig.Actions.Start(task, Folder);
        rig.Settle();
        refused = false;
        rig.Order.Clear();

        var answered = rig.Actions.AnswerTrust(task.Id, TrustQuestion.TrustOption);
        rig.Settle();

        Assert.True(answered.HasValue);
        Assert.True(answered.Value.IsSuccess);
        Assert.Equal([$"trust {Folder}", $"start {Folder}"], rig.Order);
        Assert.False(rig.TaskOf(task.Id).Question.HasValue);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown == TrustQuestion.Trusted(Folder));
        // No clicked start attaches a terminal (task 4bbdcaf7), this one included.
        Assert.Empty(rig.Launches);
    }

    // Review of Deskbar task 9b507251: Yes whose trust did not reach Claude's file is refused again. Asking the same
    // question again would loop on every click, so the terminal's offer comes instead, and the task, which has no session,
    // goes back to the backlog and to Petre.
    [Fact]
    public void Yes_refused_again_offers_the_terminal_instead_of_the_same_question()
    {
        using var rig = new Rig { TrustsTerminal = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = folder => Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.");
        rig.Actions.Start(task, Folder);
        rig.Settle();

        rig.Actions.AnswerTrust(task.Id, TrustQuestion.TrustOption);
        rig.Settle();

        var after = rig.TaskOf(task.Id);
        Assert.False(TrustQuestion.Asks(after));
        Assert.Contains(rig.Asked, a => a.EndsWith(ClaudeTaskActions.TaskTrustQuestion, StringComparison.Ordinal));
        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.Backlog, after.Status);
        Assert.Equal(Assignee.Me, after.Assignee);
    }

    // Deskbar task 9b507251: No settles the question, writes no trust and starts nothing; any other words are a comment.
    [Fact]
    public void No_to_the_trust_question_starts_nothing()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = folder => Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.");
        rig.Actions.Start(task, Folder);
        rig.Settle();
        rig.Order.Clear();
        var starts = rig.Starts.Count;

        Assert.False(rig.Actions.AnswerTrust(task.Id, "maybe later").HasValue);
        var answered = rig.Actions.AnswerTrust(task.Id, TrustQuestion.NoOption);
        rig.Settle();

        Assert.True(answered.HasValue);
        Assert.Empty(rig.Order);
        Assert.Equal(starts, rig.Starts.Count);
        Assert.False(rig.TaskOf(task.Id).Question.HasValue);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown == TrustQuestion.Declined);
        // Not handed to Claude in progress, as settling a question does: there is no session.
        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.Backlog, rig.TaskOf(task.Id).Status);
        Assert.Equal(Assignee.Me, rig.TaskOf(task.Id).Assignee);
        Assert.False(rig.Actions.AnswerTrust(task.Id, TrustQuestion.TrustOption).HasValue);
    }

    // Review Focus 4: an untrusted folder for a task that already waits on another question, which the trust question must
    // not replace (Deskbar task 9b507251). Claude's own words go into the thread, and Petre is offered a terminal there
    // to accept the trust prompt himself; no second start, no retry. Since task f77ad68c the claude in that terminal is
    // the task's own session (`wt -w new -d <folder> claude "<join line>"`), so what he types there after the trust is
    // about the task.
    [Fact]
    public void An_untrusted_folder_of_a_task_asking_something_else_offers_a_terminal_running_the_tasks_session()
    {
        using var rig = new Rig { TrustsTerminal = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        Assert.True(rig.Tasks.Ask(task.Id, "Merge PR 512").IsSuccess);
        rig.StartAnswer = folder => Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.");

        Assert.True(rig.Actions.Start(task, Folder).IsSuccess);
        rig.Settle();

        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("Workspace not trusted"));
        Assert.Contains(rig.Asked, a => a.EndsWith(ClaudeTaskActions.TaskTrustQuestion, StringComparison.Ordinal));
        Assert.Equal(ClaudeStart.TrustWindow(Folder, "claude", ClaudeStart.TerminalJoin(task.Id)), Assert.Single(rig.Launches), LaunchComparer.Instance);
        Assert.Single(rig.Starts);
    }

    // Task f77ad68c: a start in a folder the user picked writes the folder's trust into Claude Code's file BEFORE
    // `claude --bg` runs, so a first start in a new folder no longer fails as untrusted. Any other start writes nothing,
    // including a `clicked` one without `trust` (`task start --anyway`, a recurring run): its folder was not the user's
    // pick.
    [Fact]
    public void A_picked_folder_is_trusted_before_the_start_and_no_other_is()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = folder =>
        {
            rig.Order.Add($"start {folder}");
            return Result.Success(SessionId);
        };

        Assert.True(rig.Actions.Start(task, Folder, clicked: true, trust: true).IsSuccess);
        rig.Settle();
        Assert.Equal([$"trust {Folder}", $"start {Folder}"], rig.Order);

        rig.Order.Clear();
        Assert.True(rig.Actions.Start(task, Folder, quiet: true, clicked: true).IsSuccess);
        rig.Settle();
        Assert.Equal([$"start {Folder}"], rig.Order);
    }

    // Task e143f762: the row menu's "Folder…" and the New workspace dialog's folder (SetUpFolder) trust the folder, and a
    // trust that was written opens nothing. The plain `claude` terminal it used to open every time was a session with no
    // task behind it.
    [Fact]
    public void A_set_up_folder_whose_trust_is_written_opens_no_terminal()
    {
        using var rig = new Rig();

        rig.Actions.SetUpFolder(rig.Sparrow, Folder);
        rig.Settle();

        Assert.Equal([$"trust {Folder}"], rig.Order);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
        Assert.Empty(rig.Told);
    }

    // Task e143f762: only a trust that could not be written (the file busy, the home folder) or whose write threw opens the
    // plain `claude` terminal, so Claude Code's own prompt asks for the trust there. Plain: no task's join line.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_set_up_folder_whose_trust_fails_opens_the_plain_claude_terminal(bool throws)
    {
        using var rig = new Rig
        {
            TrustAnswer = _ => throws ? throw new System.IO.IOException("busy") : Result.Failure("the file is busy"),
        };

        rig.Actions.SetUpFolder(rig.Sparrow, Folder);
        // The fallback waits for the UI scheduler, the failure path as much as the success one.
        Assert.Empty(rig.Launches);
        rig.Settle();

        Assert.Equal(ClaudeStart.TrustWindow(Folder, "claude", null), Assert.Single(rig.Launches), LaunchComparer.Instance);
        Assert.Empty(rig.Told);
    }

    // Review of task f77ad68c: the trust is written on a background thread, but the start that follows touches state that
    // lives on the UI thread alone (ClaudeSessions' launching set, the board), so it waits for the UI scheduler.
    [Fact]
    public void The_start_after_the_trust_runs_on_the_ui_scheduler()
    {
        var pool = new TestScheduler();
        using var rig = new Rig(pool);
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.Start(task, Folder, clicked: true, trust: true).IsSuccess);
        Assert.Empty(rig.Order);

        pool.AdvanceBy(1);
        Assert.Equal([$"trust {Folder}"], rig.Order);
        Assert.Empty(rig.Starts);

        rig.Settle();
        Assert.Single(rig.Starts);
    }

    // Offer trusts what the user picked from the pick list, and not the task's one folder, which it starts in without a
    // list: a guess nobody looked at still meets Claude Code's own trust prompt.
    [Fact]
    public void Offer_trusts_a_folder_picked_from_the_list_and_not_a_lone_guess() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var lone = rig.ClaudeTask();
        rig.Listed();

        rig.Actions.Offer(lone.Id);
        rig.Settle();
        Assert.Single(rig.Starts);
        Assert.Empty(rig.Order);

        rig.Tasks.Create("B", rig.Sparrow, new TaskSession("s-b", @"E:\work\iam.ge", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        var note = rig.Tasks.AddNote("Write the docs", rig.Sparrow).Value;
        rig.Pick = _ => @"E:\work\iam.ge";
        rig.Actions.Offer(note.Id);
        Assert.Single(rig.Picks);
        rig.Settle();
        Assert.Equal([@"trust E:\work\iam.ge"], rig.Order);
    });

    // A trust that cannot be written (Claude Code never ran here, so it has no .claude.json) does not stop the start:
    // `claude --bg` runs and its own "not trusted" answer offers the terminal, as before.
    [Fact]
    public void A_trust_that_cannot_be_written_still_starts()
    {
        using var rig = new Rig { TrustAnswer = _ => Result.Failure("no .claude.json") };
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.Start(task, Folder, clicked: true, trust: true).IsSuccess);
        rig.Settle();

        Assert.Equal([$"trust {Folder}"], rig.Order);
        Assert.Single(rig.Starts);
        Assert.Empty(rig.Told);
    }

    // Task abfe1db8, the case in the report: on a terminal server without Windows Terminal, "Yes" to the trust question
    // opened nothing ("Could not start wt.exe"). It opens a console running claude in the folder instead, on the task's
    // join line (task f77ad68c).
    [Fact]
    public void Without_windows_terminal_the_trust_window_is_a_console()
    {
        using var rig = new Rig { TrustsTerminal = true, HasTerminal = false };
        var task = rig.ClaudeTask();
        rig.Listed();
        // Waiting on another question, so the refusal still offers the terminal (Deskbar task 9b507251).
        Assert.True(rig.Tasks.Ask(task.Id, "Merge PR 512").IsSuccess);
        rig.StartAnswer = folder => Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.");

        rig.Actions.Start(task, Folder);
        rig.Settle();

        Assert.Empty(rig.Launches);
        var console = Assert.Single(rig.Consoles);
        Assert.Equal("claude", console.Program);
        Assert.Equal([ClaudeStart.TerminalJoin(task.Id)], console.Arguments);
        Assert.Equal(Folder, console.WorkingDirectory);
        Assert.False(console.Title.HasValue);
        Assert.Empty(rig.Told);
    }

    // Task 3641561d: "Start Claude on this" on a machine without Claude Code. Instead of only the not-found message, Petre
    // is asked whether to install it, and "Yes" opens a terminal in the chosen folder running the official installer and
    // then claude, expected on the task's workspace like every other window Deskbar opens for a task. The question is the
    // whole answer, so nothing else is told and nothing is said in the thread.
    [Fact]
    public void Without_claude_a_start_offers_to_install_it_in_a_terminal()
    {
        using var rig = new Rig { Installed = false, Installs = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("Claude Code is not installed where Deskbar can find it.");

        Assert.True(rig.Actions.Start(task, Folder).IsSuccess);
        rig.Settle();

        var asked = Assert.Single(rig.Asked);
        Assert.Contains(Folder, asked);
        Assert.EndsWith(ClaudeTaskActions.InstallQuestion, asked, StringComparison.Ordinal);
        Assert.Equal(ClaudeStart.InstallWindow(Folder, ClaudeStart.TerminalJoin(task.Id)), Assert.Single(rig.Launches), LaunchComparer.Instance);
        Assert.True(rig.Harness.Manager.AwaitsAny("WindowsTerminal"));
        Assert.Empty(rig.Told);
        Assert.Empty(rig.TaskOf(task.Id).Comments);
    }

    // Without Windows Terminal the installer runs in a console of PowerShell's own, expected by that process's name.
    [Fact]
    public void Without_claude_or_windows_terminal_the_install_runs_in_a_console()
    {
        using var rig = new Rig { Installed = false, Installs = true, HasTerminal = false };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("Claude Code is not installed where Deskbar can find it.");

        rig.Actions.Start(task, Folder);
        rig.Settle();

        Assert.Empty(rig.Launches);
        Assert.Equal("powershell.exe", Assert.Single(rig.Consoles).Program);
        Assert.True(rig.Harness.Manager.AwaitsAny("powershell"));
    }

    // "No" installs nothing; the reason, with the way to install by hand, stays in the task's thread.
    [Fact]
    public void Without_claude_declining_the_install_leaves_the_reason_in_the_thread()
    {
        using var rig = new Rig { Installed = false, Installs = false };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("Claude Code is not installed where Deskbar can find it.");

        rig.Actions.Start(task, Folder);
        rig.Settle();

        Assert.Single(rig.Asked);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("not installed"));
        Assert.Empty(rig.Told);
    }

    // Task eb28fb28: Claude Code missing along with GitHub CLI. The one question names both, and Yes opens one window
    // that installs both (ToolSetup), ending on the installed claude on the task's join line.
    [Fact]
    public void Without_claude_the_install_also_takes_the_other_missing_tools()
    {
        using var rig = new Rig { Installed = false, Installs = true, Missing = [SetupTool.GitHubCli, SetupTool.ClaudeCode] };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("Claude Code is not installed where Deskbar can find it.");

        rig.Actions.Start(task, Folder);
        rig.Settle();

        Assert.Contains("GitHub CLI", Assert.Single(rig.Asked));
        Assert.Equal(
            ClaudeStart.SetupWindow(Folder, [SetupTool.GitHubCli, SetupTool.ClaudeCode], null, ClaudeStart.TerminalJoin(task.Id)),
            Assert.Single(rig.Launches), LaunchComparer.Instance);
    }

    // Task eb28fb28, Petre's pick A: Claude Code is there but Git is not. Before the clicked start, he is asked; Yes opens
    // the setup window in the folder, which installs Git and then runs the found claude on the task's join line, so that
    // window is the session and no background start is made.
    [Fact]
    public void Missing_git_is_offered_before_a_clicked_start_and_yes_makes_the_setup_window_the_session()
    {
        using var rig = new Rig { Installs = true, Missing = [SetupTool.Git] };
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.Start(task, Folder, clicked: true).IsSuccess);
        rig.Settle();

        Assert.Contains("Git", Assert.Single(rig.Asked));
        Assert.Empty(rig.Starts);
        Assert.Equal(
            ClaudeStart.SetupWindow(Folder, [SetupTool.Git], "claude", ClaudeStart.TerminalJoin(task.Id)),
            Assert.Single(rig.Launches), LaunchComparer.Instance);
    }

    // No starts the session as if nothing had been asked, and the next start of this run asks nothing.
    [Fact]
    public void Declining_the_setup_starts_anyway_and_is_not_asked_again_this_run()
    {
        using var rig = new Rig { Installs = false, Missing = [SetupTool.GitHubCli] };
        var task = rig.ClaudeTask();
        rig.Listed();

        rig.Actions.Start(task, Folder, clicked: true);
        rig.Settle();
        rig.Actions.Start(task, Folder, clicked: true);
        rig.Settle();

        Assert.Single(rig.Asked);
        Assert.Equal(2, rig.Starts.Count);
    }

    // A start nobody clicked (the pipe, a subtask's own session, a recurring run) never asks: nobody is there to answer.
    [Fact]
    public void A_quiet_start_never_offers_the_setup()
    {
        using var rig = new Rig { Installs = true, Missing = [SetupTool.Git, SetupTool.GitHubCli] };
        var task = rig.ClaudeTask();
        rig.Listed();

        rig.Actions.Start(task, Folder, quiet: true);
        rig.Settle();

        Assert.Empty(rig.Asked);
        Assert.Single(rig.Starts);
    }

    // Manage's "Install what is missing": the setup window in the home folder for exactly what is missing, with the found
    // claude and no task; nothing missing opens nothing.
    [Fact]
    public void Install_tools_opens_the_setup_window_for_what_is_missing_only()
    {
        using var rig = new Rig { Missing = [] };
        Assert.True(rig.Actions.InstallTools().IsSuccess);
        Assert.Empty(rig.Launches);

        rig.Missing = [SetupTool.Git, SetupTool.GitHubCli];
        Assert.True(rig.Actions.InstallTools().IsSuccess);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(ClaudeStart.SetupWindow(home, [SetupTool.Git, SetupTool.GitHubCli], "claude"), Assert.Single(rig.Launches), LaunchComparer.Instance);
    }

    // A failure while claude IS installed is not an install question, whatever it says.
    [Fact]
    public void With_claude_installed_a_failure_is_told_not_offered_an_install()
    {
        using var rig = new Rig { Installs = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("claude exited with code 1.");

        rig.Actions.Start(task, Folder);
        rig.Settle();

        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Launches);
        Assert.Single(rig.Told);
    }

    // A session Claude Code listed late (LateListing; the start's wait ended before `claude agents` showed it) did start,
    // and its claim joins it to the task when it shows up. So no message box ("Deskbar could not start a Claude session"
    // over a body saying it started was the report), and the thread keeps the line as it is, with no "Could not start".
    [Fact]
    public void A_late_listed_start_is_said_in_the_thread_only()
    {
        using var rig = new Rig { Installs = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        var line = LateListing.Line("4643b31d", Folder, 12);
        rig.StartAnswer = _ => Result.Failure<string>(line);

        rig.Actions.Start(task, Folder);
        rig.Settle();

        Assert.Empty(rig.Told);
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Launches);
        Assert.Equal(line, Assert.Single(rig.TaskOf(task.Id).Comments).Markdown);
    }

    // The same start nobody clicked for (a subtask's own session, `task start` through the pipe) says the line as it is too.
    [Fact]
    public void A_late_listed_quiet_start_says_the_line_without_could_not_start()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        var line = LateListing.Line("4643b31d", Folder, 12);
        rig.StartAnswer = _ => Result.Failure<string>(line);

        rig.Actions.Start(task, Folder, quiet: true);
        rig.Settle();

        Assert.Empty(rig.Told);
        Assert.Equal(line, Assert.Single(rig.TaskOf(task.Id).Comments).Markdown);
    }

    // A recurring task's scheduled run (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md,
    // "A run starts"): nobody clicked, so a failure is the caller's (RecurringRunner notes it and asks its own question).
    // Nothing is said in the thread from here, no message box, no install or trust offer, and no window.
    [Fact]
    public void A_quiet_start_hands_its_failure_to_the_caller_and_says_nothing_else()
    {
        using var rig = new Rig { TrustsTerminal = true, Installs = true };
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = folder => Result.Failure<string>($"Workspace not trusted. Run `claude` in {folder} once and accept the trust prompt, then retry.");
        var failed = new List<string>();

        Assert.True(rig.Actions.Start(task, Folder, Maybe.From("sonnet"), quiet: true, failed: failed.Add).IsSuccess);
        rig.Settle();

        Assert.StartsWith("Workspace not trusted.", Assert.Single(failed), StringComparison.Ordinal);
        Assert.Equal([Maybe.From("sonnet")], rig.Models);
        Assert.Empty(rig.TaskOf(task.Id).Comments);
        Assert.Empty(rig.Told);
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Launches);
    }

    // Task 7b17a573 (Petre: "only start a task and don't open a terminal. ... don't even take me away from my current
    // thread"): the add boxes' Enter and play button start through OfferInBackground. The session starts in the task's
    // one folder, but no terminal is attached and the desktop stays where it was, and nothing is told or asked. Since
    // Deskbar task 2d3ccb8d the task's own window opened here, before the start. Since task bb7c200c (Petre: "starting
    // a new task shouldn't open a new window immediately. let it start in the bg") nothing opens: the bar's "running ·
    // pending" chip lists the task, and the start is remembered so the chip's list lights it (LastAddStart).
    [Fact]
    public void A_background_start_opens_nothing_and_is_remembered_for_the_chip() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        var before = rig.Harness.Desktops.CurrentId;

        rig.Actions.OfferInBackground(task.Id);
        rig.Settle();

        Assert.Equal([("Fix the bar", Folder)], rig.Starts);
        Assert.Empty(rig.TaskWindows);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
        Assert.Empty(rig.BroughtForward);
        Assert.Equal(before, rig.Harness.Desktops.CurrentId);
        Assert.Empty(rig.Told);
        Assert.Empty(rig.Asked);
        Assert.Equal(Maybe.From(task.Id), rig.Actions.LastAddStart);
    });

    // Task 567c28f9 (Petre: "two more buttons for adding a note and adding a task AND opening its window"): the add rows'
    // open-in-window button starts through OfferInBackgroundAndOpen. The start is the background one (no terminal, the
    // desktop left alone, remembered for the chip), and the task's own window opens after it, once the start has gone
    // off. The add row's `opened` is told just before the window opens, so it never hands the keyboard back over it.
    [Fact]
    public void An_open_in_window_start_opens_the_tasks_window_after_the_start() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        var windowsWhenOpened = new List<int>();

        rig.Actions.OfferInBackgroundAndOpen(task.Id, () => windowsWhenOpened.Add(rig.OpenedWindows.Count));
        rig.Settle();

        Assert.Equal([("Fix the bar", Folder)], rig.Starts);
        Assert.Equal([(task.Id, 1)], rig.OpenedWindows);
        Assert.Equal([0], windowsWhenOpened);
        Assert.Empty(rig.TaskWindows);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
        Assert.Empty(rig.Told);
        Assert.Equal(Maybe.From(task.Id), rig.Actions.LastAddStart);
    });

    // The window opens when the start goes off, not when Claude answers (task 567c28f9; review: Start's Result says only
    // that it went off). So a start Claude then fails still has its window, and the failure is told as any start's is.
    [Fact]
    public void A_failed_open_in_window_start_keeps_its_window_and_is_told() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("claude exited with code 1.");

        rig.Actions.OfferInBackgroundAndOpen(task.Id);
        rig.Settle();

        Assert.Contains("claude exited with code 1.", Assert.Single(rig.Told), StringComparison.Ordinal);
        Assert.Equal([(task.Id, 1)], rig.OpenedWindows);
    });

    // A refused open-in-window start (the task is closed) opens no window and never tells the add row a window opened.
    [Fact]
    public void A_refused_open_in_window_start_opens_nothing() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        Assert.True(rig.Tasks.Close(task.Id, stoppingClaude: true, anyway: true).IsSuccess);
        var opened = 0;

        rig.Actions.OfferInBackgroundAndOpen(task.Id, () => opened++);
        rig.Settle();

        Assert.Empty(rig.Starts);
        Assert.Empty(rig.OpenedWindows);
        Assert.Equal(0, opened);
    });

    // An open-in-window start answered No at the usage reserve is held as any add box's start is: the task is kept and
    // shown in the tasks panel (ShowHeldTask), and no window of its own opens (task 567c28f9). Since task 6ea4e6fb that
    // hold is a CAPPED start (none past the cap), which waits in ClaudeSessions' queue until the usage allows, as
    // An_add_box_start_refused_at_the_reserve_keeps_the_task_and_queues_its_start checks for the plain add box. The two
    // merged on the same day, and this test still expected no start at all.
    [Fact]
    public void An_open_in_window_start_held_at_the_reserve_shows_the_panel_only() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.PastReserve = false;

        rig.Actions.OfferInBackgroundAndOpen(task.Id);
        rig.Settle();

        Assert.Equal([(task.Title, Folder)], rig.Starts);
        Assert.Empty(rig.UncappedStarts);
        Assert.Single(rig.TaskWindows);
        Assert.Equal(task.Id, rig.TaskWindows[0].Task);
        Assert.Empty(rig.OpenedWindows);
    });

    // Task 4bbdcaf7 (Petre: "starting a task by pressing the play shouldn't open the terminal, just start it"): the
    // menus' "Start Claude on this", the line's Start Claude button and the play buttons on a task's thread and page all
    // start through Offer. The session starts in the background: no terminal, no console, nothing brought forward, the
    // desktop left where it was, and no task window either, since the task is already in front of him.
    [Fact]
    public void A_clicked_start_runs_in_the_background_with_no_terminal_and_no_task_window() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        var before = rig.Harness.Desktops.CurrentId;

        rig.Actions.Offer(task.Id);
        rig.Settle();

        Assert.Equal([("Fix the bar", Folder)], rig.Starts);
        Assert.Empty(rig.Launches);
        Assert.Empty(rig.Consoles);
        Assert.Empty(rig.BroughtForward);
        Assert.Empty(rig.TaskWindows);
        Assert.Equal(before, rig.Harness.Desktops.CurrentId);
        Assert.Empty(rig.Told);
        Assert.Empty(rig.Asked);
        // Not an add box's start: the chip's list lights nothing for it.
        Assert.False(rig.Actions.LastAddStart.HasValue);
    });

    // A background start that fails is told as a clicked start's failure is (task 7b17a573): Petre asked for it, and
    // nothing runs. No window opens for it either (task bb7c200c): the box that tells it is the one thing to see.
    [Fact]
    public void A_failed_background_start_is_told_and_opens_no_window() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("claude exited with code 1.");

        rig.Actions.OfferInBackground(task.Id);
        rig.Settle();

        Assert.Contains("claude exited with code 1.", Assert.Single(rig.Told), StringComparison.Ordinal);
        Assert.Empty(rig.TaskWindows);
        Assert.Empty(rig.Launches);
    });

    // A refusal before the start (here the task is closed) opens no task window: nothing was started, so there is
    // nothing to show beyond the refusal itself.
    [Fact]
    public void A_refused_background_start_opens_no_task_window() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        // Past both refusals a plain close of this task meets: Claude still working on it (its session has no end,
        // task 37cd7081) and the task not finished (task 579f2e4c).
        Assert.True(rig.Tasks.Close(task.Id, stoppingClaude: true, anyway: true).IsSuccess);

        rig.Actions.OfferInBackground(task.Id);
        rig.Settle();

        Assert.Empty(rig.Starts);
        Assert.Empty(rig.TaskWindows);
        Assert.Single(rig.Told);
    });

    // Deskbar task b120db86 (Petre: "no should still create a task, but not start it"): an add box's start answered No in
    // the usage reserve keeps the task it added and shows it in the tasks panel (ShowHeldTask), so it does not look
    // dropped. Since task 6ea4e6fb (Petre: "they should be added to the tasks that will be picked up automatically") No
    // also hands it to the CAPPED start, not the click's uncapped one: inside the reserve ClaudeSessions queues it under
    // "Waits to start: usage reserve ...", and it goes once the usage allows. It did not go now, so the chip's list has
    // no add-box start to light.
    [Fact]
    public void An_add_box_start_refused_at_the_reserve_keeps_the_task_and_queues_its_start() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.PastReserve = false;

        rig.Actions.OfferInBackground(task.Id);
        rig.Settle();

        Assert.Equal([OwnWork.AddAndStart], rig.ReserveAsked);
        Assert.Equal([(task.Title, Folder)], rig.Starts);
        Assert.Empty(rig.UncappedStarts);
        Assert.Single(rig.TaskWindows);
        Assert.Equal(task.Id, rig.TaskWindows[0].Task);
        Assert.Contains(rig.Tasks.Board.Tasks, t => t.Id == task.Id);
        Assert.Empty(rig.Told);
        Assert.False(rig.Actions.LastAddStart.HasValue);
    });

    // The add box's Yes at the reserve still starts now, past the cap, as his click.
    [Fact]
    public void An_add_box_start_let_past_the_reserve_starts_uncapped() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();

        rig.Actions.OfferInBackground(task.Id);
        rig.Settle();

        Assert.Equal([task.Title], rig.UncappedStarts);
        Assert.Empty(rig.TaskWindows);
        Assert.Equal(task.Id, rig.Actions.LastAddStart.GetValueOrDefault());
    });

    // The menu's Start Claude on this, refused at the reserve, still asks the plain start question and opens nothing:
    // the task was already there, and the line it was started from shows it.
    [Fact]
    public void A_menu_start_refused_at_the_reserve_opens_nothing() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.PastReserve = false;

        rig.Actions.Offer(task.Id);
        rig.Settle();

        Assert.Equal([OwnWork.Start], rig.ReserveAsked);
        Assert.Empty(rig.Starts);
        Assert.Empty(rig.TaskWindows);
        Assert.Empty(rig.Launches);
    });

    // Deskbar task 27fd078f (Petre: "yes doesn't start it"): on a workspace with several folders the pick list opens
    // straight from the click, with no box before it, and the usage reserve's question comes once a folder is picked.
    // Yes then starts there; No starts nothing. Before, the question came first and the pick list opened the moment its
    // box closed, and his Yes was followed by nothing at all.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Several_folders_pick_first_and_ask_the_reserve_after(bool yes) => StaThread.Run(() =>
    {
        using var rig = new Rig();
        rig.Tasks.Create("A", rig.Sparrow, new TaskSession("s-a", @"C:\repos\Deskbar\.claude\worktrees\a", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.Tasks.Create("B", rig.Gepha, new TaskSession("s-b", @"E:\work\iam.ge", DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.EditorNames = ["iam.ge"];
        var note = rig.Tasks.AddNote("Write the docs", rig.Sparrow).Value;
        rig.Listed();
        rig.PastReserve = yes;

        // The reserve is asked only once the pick has answered.
        rig.Pick = pick =>
        {
            Assert.Empty(rig.ReserveAsked);
            return pick.Offered[0];
        };
        rig.Actions.Offer(note.Id);

        Assert.Single(rig.Picks);
        // The pick is trusted first and started from the UI scheduler after it (task f77ad68c).
        rig.Settle();
        Assert.Equal([OwnWork.Start], rig.ReserveAsked);
        if (yes) Assert.Equal([("Write the docs", @"C:\repos\Deskbar")], rig.Starts);
        else Assert.Empty(rig.Starts);
    });

    // PickFolder is Offer's folder half, which a repeat set from the menu uses too (task 0b78269e): one folder is the
    // answer at once, with no pick window.
    [Fact]
    public void PickFolder_with_one_folder_answers_at_once()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        var chosen = new List<string>();

        rig.Actions.PickFolder(task, chosen.Add);

        Assert.Equal([Folder], chosen);
        Assert.Empty(rig.Starts);
    }

    // With the feature off, nothing starts and Petre is told why.
    [Fact]
    public void Nothing_starts_while_the_feature_is_off() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        Assert.True(rig.Harness.Manager.SetClaudeTasks(false).IsSuccess);

        rig.Actions.Offer(task.Id);
        Assert.True(rig.Actions.Start(task, Folder).IsFailure);

        Assert.Equal([ClaudeTaskActions.FeatureOff], rig.Told);
        Assert.Empty(rig.Starts);
    });

    // Final review, item 4: a resumed session goes through the same rule as one found listed. One the list shows as
    // interactive (someone sits in it) is not attached to: its editor window comes forward instead.
    [Fact]
    public void A_resumed_session_that_is_interactive_goes_to_its_editor_not_a_terminal()
    {
        using var rig = new Rig { Editor = Maybe.From((nint)0x77), ResumeAnswer = s => Agent(s.Id, background: false) };
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.Go(task).IsSuccess);
        rig.Settle();

        Assert.Single(rig.Resumes);
        Assert.Empty(rig.Launches);
        Assert.Equal([new WindowHandle(0x77)], rig.BroughtForward);
    }

    // Final review, item 3: a task the keeper gave up on waits for Petre. A double-click that brings its session back
    // (resumed, or found running) is him acting on it: the task goes back to In progress with no question, and the
    // session's old resumes are forgotten so the loop guard does not give up again at once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Bringing_back_a_given_up_task_clears_the_give_up(bool alreadyListed)
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        Assert.True(rig.Tasks.Ask(task.Id, SessionKeeper.LoopGaveUp).IsSuccess);
        if (alreadyListed) rig.Listed(Agent(SessionId, background: true));
        else rig.Listed();

        Assert.True(rig.Actions.Go(rig.TaskOf(task.Id)).IsSuccess);
        rig.Settle();

        var now = rig.TaskOf(task.Id);
        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.InProgress, now.Status);
        Assert.True(now.Question.HasNoValue);
        Assert.Equal([SessionId], rig.Forgotten);
        Assert.Single(rig.Launches);
        Assert.Equal(alreadyListed ? 0 : 1, rig.Resumes.Count);
    }

    // A question a SESSION asked is not a give-up: bringing its window forward answers nothing.
    [Fact]
    public void Going_to_a_task_waiting_on_a_sessions_question_leaves_it_waiting()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        Assert.True(rig.Tasks.Ask(task.Id, "OK to merge?").IsSuccess);
        rig.Listed(Agent(SessionId, background: true));

        Assert.True(rig.Actions.Go(rig.TaskOf(task.Id)).IsSuccess);

        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, rig.TaskOf(task.Id).Status);
        Assert.Empty(rig.Forgotten);
    }

    // Final review, item 12: `claude` missing makes the start fail after Start answered "under way". The reason goes to
    // the thread and to Petre at once; so does a terminal that cannot open (`wt` missing).
    [Fact]
    public void A_start_that_fails_or_a_window_that_cannot_open_is_told()
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed();
        rig.StartAnswer = _ => Result.Failure<string>("Could not run claude: The system cannot find the file specified.");

        Assert.True(rig.Actions.Start(task, Folder).IsSuccess);
        rig.Settle();

        Assert.Contains(rig.Told, t => t.Contains("Could not run claude"));
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("Could not run claude"));
        Assert.Empty(rig.Asked);

        rig.Told.Clear();
        rig.StartAnswer = _ => Result.Success("6785e6b5-0d8f-4a51-9a3e-1c2b3d4e5f60");
        rig.LaunchAnswer = _ => Result.Failure<int?>("Could not start wt: The system cannot find the file specified.");
        Assert.True(rig.Actions.Start(task, Folder).IsSuccess);
        rig.Settle();

        Assert.Contains(rig.Told, t => t.Contains("Could not start wt"));
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("Could not start wt"));
    }

    // Task 37cd7081: "Stop Claude and close" closes the task past the live-session refusal, then stops each of its running
    // background sessions by short id and says so in the thread. A VS Code or terminal session is not stopped (`claude
    // stop` cannot), and the thread says its window stays open.
    [Fact]
    public void Stop_and_close_closes_then_stops_the_background_sessions() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        var other = "22222222-3333-4444-5555-666666666666";
        Assert.True(rig.Tasks.Join(task.Id, new TaskSession(other, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).IsSuccess);
        rig.Listed(Agent(SessionId, background: true, busy: true), Agent(other, background: false));
        Assert.Equal(TaskViews.ClaudeStillWorkingRefusal, rig.Tasks.Close(task.Id).Error);

        Assert.True(rig.Actions.StopAndClose(rig.TaskOf(task.Id)).IsSuccess);
        rig.Settle();

        Assert.Equal(TaskStatus.Closed, rig.TaskOf(task.Id).Status);
        Assert.Equal([SessionId[..8]], rig.Stopped);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.StartsWith("Claude stopped by Deskbar"));
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.StartsWith("Claude's window is still open"));
    });

    // Deskbar-reports #95: `task end-sessions` answered "Ending 1 session" while the only end was refused at once (a hosted
    // session its server could not take yet), and nothing ended. A refused end is not counted, and when every end is refused
    // the answer is the refusal, so the caller hears why instead of a success.
    [Fact]
    public void End_sessions_refused_at_once_answers_the_refusal() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));
        rig.EndAnswer = _ => Result.Failure<string>("IT-PC094 has not reported this session yet.");

        var ended = rig.Actions.EndSessions(rig.TaskOf(task.Id));

        Assert.Equal("IT-PC094 has not reported this session yet.", ended.Error);
        Assert.Equal([SessionId], rig.Ended);
    });

    // Deskbar-reports #95: with two sessions and one end refused, the count is the one that was started.
    [Fact]
    public void End_sessions_counts_only_the_ends_that_started() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        var other = "22222222-3333-4444-5555-666666666666";
        Assert.True(rig.Tasks.Join(task.Id, new TaskSession(other, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).IsSuccess);
        rig.Listed(Agent(SessionId, background: true), Agent(other, background: true));
        rig.EndAnswer = session => session.Id == other ? Result.Failure<string>("refused") : Result.Success("ended");

        var ended = rig.Actions.EndSessions(rig.TaskOf(task.Id));
        rig.Settle();

        Assert.Equal(1, ended.Value);
        Assert.Equal(2, rig.Ended.Count);
    });

    // Task e58a63c4: the Stop button ends the turn of each background session working on the task, by its short id, keeps
    // the task open and says so in the thread. A session that is idle, or one in a VS Code or terminal window (which
    // `claude stop` would kill rather than interrupt), is left alone.
    [Fact]
    public void Stop_turn_stops_only_the_working_background_sessions() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        var window = "22222222-3333-4444-5555-666666666666";
        Assert.True(rig.Tasks.Join(task.Id, new TaskSession(window, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).IsSuccess);
        rig.ListedWorking(Agent(SessionId, background: true, busy: true), Agent(window, background: false, busy: true));

        Assert.True(rig.Actions.CanStopTurn(rig.TaskOf(task.Id)));
        Assert.True(rig.Actions.StopTurn(rig.TaskOf(task.Id)).IsSuccess);
        rig.Settle();

        Assert.Equal([(SessionId, SessionId[..8])], rig.TurnsStopped);
        Assert.Empty(rig.Stopped);
        Assert.NotEqual(TaskStatus.Closed, rig.TaskOf(task.Id).Status);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.StartsWith("Stopped Claude's turn"));
    });

    // A stopped session still reads as working for a while (ClaudeActivity's hold, a resumed session listing busy), so the
    // button stays away for the stop's hold and a second press is refused, instead of stopping an idle session again.
    // Once the hold is over, a session that is working again can be stopped again.
    [Fact]
    public void A_session_just_stopped_cannot_be_stopped_again_until_the_hold_is_over() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        var busy = Agent(SessionId, background: true, busy: true);
        rig.ListedWorking(busy);
        Assert.True(rig.Actions.StopTurn(rig.TaskOf(task.Id)).IsSuccess);
        rig.Settle();

        rig.Listed(busy);
        Assert.False(rig.Actions.CanStopTurn(rig.TaskOf(task.Id)));
        Assert.Contains("a moment ago", rig.Actions.StopTurn(rig.TaskOf(task.Id)).Error);

        rig.Clock.AdvanceBy(TimeSpan.FromSeconds(91).Ticks);
        rig.Listed(busy);
        Assert.True(rig.Actions.CanStopTurn(rig.TaskOf(task.Id)));
        rig.Settle();
        Assert.Single(rig.TurnsStopped);
    });

    // Nothing to stop: an idle background session, and a busy one in a window, which is told to press Esc there.
    [Fact]
    public void Stop_turn_is_refused_when_no_background_session_is_working() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));
        Assert.False(rig.Actions.CanStopTurn(rig.TaskOf(task.Id)));
        Assert.Contains("not working", rig.Actions.StopTurn(rig.TaskOf(task.Id)).Error);

        rig.ListedWorking(Agent(SessionId, background: false, busy: true));
        Assert.False(rig.Actions.CanStopTurn(rig.TaskOf(task.Id)));
        Assert.Contains("press Esc there", rig.Actions.StopTurn(rig.TaskOf(task.Id)).Error);
        rig.Settle();
        Assert.Empty(rig.TurnsStopped);
    });

    // Task 3cd6deba, the Compact button: the session goes to the Compact seam (ClaudeSessions decides stop and resume from
    // its own fresh read), and the thread says before and after, and "idle again" exactly when the seam says it resumed.
    [Fact]
    public void Compact_hands_the_session_to_the_seam_and_notes_the_sizes_and_the_resume() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));

        Assert.True(rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
        rig.Settle();

        Assert.Equal([SessionId], rig.Compacted);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("from 180K to 12K tokens") && c.Markdown.Contains("idle again"));
    });

    // An ended session was not resumed (the seam answers Resumed false), so the thread does not say it is idle again.
    [Fact]
    public void Compact_an_ended_session_does_not_say_it_is_idle_again() => StaThread.Run(() =>
    {
        using var rig = new Rig { CompactAnswer = () => Result.Success(new SessionCompaction(Maybe.From((Before: 150_000L, After: 9_000L)), false)) };
        var task = rig.ClaudeTask();
        rig.Listed();

        Assert.True(rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
        rig.Settle();

        Assert.Equal([SessionId], rig.Compacted);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("from 150K to 9K tokens"));
        Assert.DoesNotContain(rig.TaskOf(task.Id).Comments, c => c.Markdown.Contains("idle again"));
    });

    // A session whose list row says busy but whose state is done (it only waits on a job of its own) has its turn over,
    // so Compact and Clear are NOT refused for it.
    [Fact]
    public void A_busy_session_whose_turn_is_over_is_not_refused() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true, busy: true) with { State = Maybe.From("done") });

        Assert.True(rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
        rig.Settle();

        Assert.Equal([SessionId], rig.Compacted);
    });

    // A compaction that fails says why in the thread.
    [Fact]
    public void A_failed_compact_is_said_in_the_thread() => StaThread.Run(() =>
    {
        using var rig = new Rig { CompactAnswer = () => Result.Failure<SessionCompaction>("still listed after the stop") };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));

        Assert.True(rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
        rig.Settle();

        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown == "still listed after the stop");
    });

    // Compact must not eat a turn in flight, nor act on a terminal session it does not own, nor on an expired one.
    [Fact]
    public void Compact_is_refused_for_a_working_a_terminal_and_an_expired_session() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();

        rig.Listed(Agent(SessionId, background: false));
        Assert.Contains("VS Code or terminal", rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).Error);

        rig.Listed();
        rig.Transcript = _ => false;
        Assert.Contains("expired", rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).Error);

        // Last: a session seen working stays "working" for a hold after its busy flag drops.
        rig.ListedWorking(Agent(SessionId, background: true, busy: true));
        Assert.Contains("working", rig.Actions.CompactSession(rig.TaskOf(task.Id), SessionId).Error);

        rig.Settle();
        Assert.Empty(rig.Compacted);
    });

    // Task 3cd6deba, the Clear button: the task's sessions are stopped through the StopTaskSessions seam, then a fresh
    // background session starts on the task in the old session's folder (a real temp folder: Clear refuses a folder that
    // is gone). The per-session `claude stop` seam is no longer used.
    [Fact]
    public void Clear_stops_the_task_sessions_then_starts_a_fresh_one_in_its_folder() => StaThread.Run(() =>
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("deskbar-clear-").FullName;
        try
        {
            using var rig = new Rig();
            var task = rig.Tasks.Create("Fix the bar", rig.Sparrow, new TaskSession(SessionId, folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
            rig.Listed(Agent(SessionId, background: true));

            Assert.True(rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
            rig.Settle();

            Assert.Equal([task.Id], rig.TaskStops);
            Assert.Empty(rig.Stopped);
            Assert.Equal(("Fix the bar", folder), Assert.Single(rig.Starts));
            // Clear starts in the background too, and like every start that goes it shows nothing (task bb7c200c).
            Assert.Empty(rig.TaskWindows);
        }
        finally
        {
            System.IO.Directory.Delete(folder, true);
        }
    });

    // Clear on an ended session still goes through the stop seam (the task's other sessions may run) and starts the fresh one.
    [Fact]
    public void Clear_an_ended_session_starts_a_fresh_one() => StaThread.Run(() =>
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("deskbar-clear-").FullName;
        try
        {
            using var rig = new Rig();
            var task = rig.Tasks.Create("Fix the bar", rig.Sparrow, new TaskSession(SessionId, folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
            rig.Listed();

            Assert.True(rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
            rig.Settle();

            Assert.Empty(rig.Stopped);
            Assert.Single(rig.Starts);
        }
        finally
        {
            System.IO.Directory.Delete(folder, true);
        }
    });

    // A stop that fails (a session of the task is working, still listed): the thread says "Not cleared: <why>" and NO
    // fresh session starts. The double-click hold is released, so the user can try again and that start goes ahead.
    [Fact]
    public void A_failed_stop_clears_nothing_and_releases_the_hold() => StaThread.Run(() =>
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("deskbar-clear-").FullName;
        try
        {
            using var rig = new Rig { TaskStopAnswer = () => Result.Failure("Claude is working on this task") };
            var task = rig.Tasks.Create("Fix the bar", rig.Sparrow, new TaskSession(SessionId, folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
            rig.Listed(Agent(SessionId, background: true));

            Assert.True(rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
            rig.Settle();

            Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown == "Not cleared: Claude is working on this task");
            Assert.Empty(rig.Starts);

            rig.TaskStopAnswer = () => Result.Success();
            Assert.True(rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
            rig.Settle();
            Assert.Single(rig.Starts);
        }
        finally
        {
            System.IO.Directory.Delete(folder, true);
        }
    });

    // A second Clear within the hold (ClearHold, on the scheduler clock) of the first is refused, so a double click does
    // not start two fresh sessions; once the hold is over a new Clear is accepted.
    [Fact]
    public void A_second_clear_within_the_hold_is_refused() => StaThread.Run(() =>
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("deskbar-clear-").FullName;
        try
        {
            using var rig = new Rig();
            var task = rig.Tasks.Create("Fix the bar", rig.Sparrow, new TaskSession(SessionId, folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
            rig.Listed(Agent(SessionId, background: true));

            Assert.True(rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
            Assert.Contains("a moment ago", rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).Error);
            rig.Settle();
            Assert.Single(rig.TaskStops);
            Assert.Single(rig.Starts);

            rig.Clock.AdvanceBy((ClaudeTaskActions.ClearHold + TimeSpan.FromSeconds(1)).Ticks);
            rig.Listed(Agent(SessionId, background: true));
            Assert.True(rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).IsSuccess);
        }
        finally
        {
            System.IO.Directory.Delete(folder, true);
        }
    });

    // Clear refuses a working session (Stop first) and a session whose folder is gone, and starts nothing.
    [Fact]
    public void Clear_is_refused_for_a_working_session_and_for_a_missing_folder() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = rig.ClaudeTask();

        rig.Listed(Agent(SessionId, background: true));
        Assert.Contains("folder is gone", rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).Error);

        // Last: a session seen working stays "working" for a hold after its busy flag drops.
        rig.ListedWorking(Agent(SessionId, background: true, busy: true));
        Assert.Contains("working", rig.Actions.ClearSession(rig.TaskOf(task.Id), SessionId).Error);

        rig.Settle();
        Assert.Empty(rig.Stopped);
        Assert.Empty(rig.Starts);
    });

    // A turn stop that fails says why in the thread.
    [Fact]
    public void A_failed_turn_stop_is_said_in_the_thread() => StaThread.Run(() =>
    {
        using var rig = new Rig { StopTurnAnswer = _ => Result.Failure("Claude's turn could not be stopped: no such session") };
        var task = rig.ClaudeTask();
        rig.ListedWorking(Agent(SessionId, background: true, busy: true));

        Assert.True(rig.Actions.StopTurn(rig.TaskOf(task.Id)).IsSuccess);
        rig.Settle();

        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown == "Claude's turn could not be stopped: no such session");
    });

    // A stop that fails leaves the task closed and says why in the thread.
    [Fact]
    public void A_failed_stop_is_said_in_the_thread() => StaThread.Run(() =>
    {
        using var rig = new Rig { StopAnswer = _ => Result.Failure("no such session") };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));

        Assert.True(rig.Actions.StopAndClose(rig.TaskOf(task.Id)).IsSuccess);
        rig.Settle();

        Assert.Equal(TaskStatus.Closed, rig.TaskOf(task.Id).Status);
        Assert.Contains(rig.TaskOf(task.Id).Comments, c => c.Markdown == "Claude could not be stopped: no such session");
    });

    // Item 12: a closed task is refused up front, from the menu and from `task start` alike, before any question.
    [Fact]
    public void Starting_on_a_closed_task_is_refused_up_front() => StaThread.Run(() =>
    {
        using var rig = new Rig { Confirms = true };
        var task = rig.ClaudeTask();
        rig.Listed(Agent(SessionId, background: true));
        Assert.True(rig.Tasks.Close(task.Id, stoppingClaude: true).IsSuccess);

        rig.Actions.Offer(task.Id);
        var started = rig.Actions.Start(task, Folder);

        Assert.Equal([RemoteControl.ClosedTaskRefusal], rig.Told);
        Assert.Equal(RemoteControl.ClosedTaskRefusal, started.Error);
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Starts);
    });

    // Task 3a872301: a task titled with a skill ("/refresh-pr 245") starts where that skill is. Two candidate folders come
    // from two tasks' sessions on Sparrow; SkillsKept says what Claude Code last listed in each.
    const string SkillFolderA = @"C:\repos\A";
    const string SkillFolderB = @"E:\work\B";

    static Maybe<IReadOnlyList<string>> Skills(params string[] names) => Maybe.From<IReadOnlyList<string>>(names);

    static TaskItem SkillRig(Rig rig)
    {
        rig.Tasks.Create("A", rig.Sparrow, new TaskSession("s-a", SkillFolderA, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.Tasks.Create("B", rig.Sparrow, new TaskSession("s-b", SkillFolderB, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        rig.Listed();
        return rig.Tasks.AddNote("/refresh-pr 245", rig.Sparrow).Value;
    }

    [Fact]
    public void A_skill_task_starts_at_once_in_the_one_folder_that_has_the_skill() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        rig.Kept = folder => folder == SkillFolderA ? Skills("humanizer") : Skills("humanizer", "refresh-pr");
        var task = SkillRig(rig);

        rig.Actions.Offer(task.Id);
        rig.Settle();

        Assert.Equal([("/refresh-pr 245", SkillFolderB)], rig.Starts);
    });

    [Fact]
    public void A_skill_task_with_no_kept_lists_offers_every_folder() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        var task = SkillRig(rig);

        rig.Actions.Offer(task.Id);

        Assert.Equal([SkillFolderA, SkillFolderB], Assert.Single(rig.Picks).Offered);
        Assert.Empty(rig.Starts);
    });

    [Fact]
    public void A_skill_task_keeps_every_folder_when_none_has_the_skill() => StaThread.Run(() =>
    {
        using var rig = new Rig();
        rig.Kept = _ => Skills("humanizer");
        var task = SkillRig(rig);

        rig.Actions.Offer(task.Id);

        Assert.Equal([SkillFolderA, SkillFolderB], Assert.Single(rig.Picks).Offered);
        Assert.Empty(rig.Starts);
    });

    // ProgramLaunch holds a list, so two launches compare by their parts.
    // RUN HERE (Deskbar task 385a564c): a command for a session on this PC runs headless (no window opens), its output goes
    // to the task's page as it comes, and its end makes the same reply a terminal run makes. Stop ends it with no reply.
    [Fact]
    public void Run_here_shows_the_output_on_the_page_and_replies_when_it_ends() => StaThread.Run(() =>
    {
        var rig = new Rig();
        var task = rig.ClaudeTask();
        var replies = new List<string>();

        var run = rig.Actions.RunCommand(task.Id, new CommandToRun("git status", CommandShell.GitBash, InPage: true));
        Assert.True(run.IsSuccess);
        run.Value.Subscribe(replies.Add);
        rig.Pieces.OnNext(new Deskbar.Hosting.HostedRunPiece("On branch main\n", null));
        rig.Clock.AdvanceBy(1);

        var page = PageRuns.Shared.Of(task.Id).Single();
        Assert.Empty(rig.Launches);
        Assert.Single(rig.HeadlessRuns);
        Assert.Equal("On branch main\n", page.Text);
        Assert.True(page.Running);
        Assert.True(page.CanStop);

        rig.Pieces.OnNext(new Deskbar.Hosting.HostedRunPiece("nothing to commit\n", 0));
        rig.Clock.AdvanceBy(1);
        Assert.Equal(0, page.ExitCode);
        Assert.Equal([CommandRun.ReplyOf(new CommandToRun("git status", CommandShell.GitBash), "On branch main\nnothing to commit\n", 0)], replies);
        // Exit 0 with its output in the reply: the block closes itself (Deskbar task 0c30019d).
        Assert.Empty(PageRuns.Shared.Of(task.Id));

        // Run here again, then Stop: no reply, and the page says it was stopped.
        var again = rig.Actions.RunCommand(task.Id, new CommandToRun("git status", CommandShell.GitBash, InPage: true));
        again.Value.Subscribe(replies.Add);
        var second = PageRuns.Shared.Of(task.Id).Single();
        second.Stop();
        Assert.Equal(PageRun.StoppedText, second.Failed);
        Assert.Single(replies);
        PageRuns.Shared.Close(second);
    });

    // STOP ON A SERVER (Deskbar-reports #129): a hosted session's Run here gets a Stop once the sender hands one over (it
    // does only for a server that can stop a run), and pressing it calls that stop and says the run was stopped. Without
    // one, as for an older server, the page offers no Stop.
    [Fact]
    public void Run_here_for_a_hosted_session_can_be_stopped_once_its_server_offers_a_stop() => StaThread.Run(() =>
    {
        var rig = new Rig();
        var task = rig.HostedTask();

        var run = rig.Actions.RunCommand(task.Id, new CommandToRun("Read-Host -AsSecureString", CommandShell.PowerShell, InPage: true));
        Assert.True(run.IsSuccess);
        var page = PageRuns.Shared.Of(task.Id).Single();
        var mirror = Assert.Single(rig.HostedRuns);
        Assert.Empty(rig.HeadlessRuns);
        Assert.False(page.CanStop);

        var stops = 0;
        mirror.Stoppable!(() =>
        {
            stops++;
            return true;
        });
        rig.Clock.AdvanceBy(1);
        Assert.True(page.CanStop);

        page.Stop();
        Assert.Equal(1, stops);
        Assert.Equal(PageRun.StoppedText, page.Failed);
        // The server's last answer after the stop changes nothing: the page already says it was stopped.
        mirror.Failed("you stopped it");
        rig.Clock.AdvanceBy(1);
        Assert.Equal(PageRun.StoppedText, page.Failed);
        PageRuns.Shared.Close(page);

        // The run's end wins the race (review): the stop says it stopped nothing, so the page waits for that end and
        // shows it, never "Stopped" for a run whose output went to the session.
        rig.Actions.RunCommand(task.Id, new CommandToRun("Get-Date", CommandShell.PowerShell, InPage: true));
        var raced = PageRuns.Shared.Of(task.Id).Single();
        var racing = rig.HostedRuns[^1];
        racing.Stoppable!(() => false);
        rig.Clock.AdvanceBy(1);
        raced.Stop();
        Assert.True(raced.Running);
        Assert.False(raced.CanStop);
        racing.Ended(0);
        rig.Clock.AdvanceBy(1);
        Assert.Equal(0, raced.ExitCode);
        Assert.Null(raced.Failed);
        // Its clean end took it off the page by itself (Deskbar task 0c30019d).
        Assert.Empty(PageRuns.Shared.Of(task.Id));
    });

    sealed class LaunchComparer : IEqualityComparer<ProgramLaunch>
    {
        public static readonly LaunchComparer Instance = new();

        public bool Equals(ProgramLaunch? a, ProgramLaunch? b) =>
            a is not null && b is not null && a.Program == b.Program && a.Arguments.SequenceEqual(b.Arguments) && a.WorkingDirectory == b.WorkingDirectory;

        public int GetHashCode(ProgramLaunch launch) => launch.Program.GetHashCode();
    }

    // Deskbar-reports #205: what a queued move asks. The server says busy for as long as a background command runs; the
    // turn is over by the Stop hook, unless a comment is on its way to the session.
    [Fact]
    public void A_hosted_session_with_only_a_background_command_running_is_not_in_a_turn_for_a_move()
    {
        using var rig = new Rig();
        // The rig's TaskService clock stands at 2026-11-23 09:00, so the scheduler starts there. As it never moves, a prompt
        // and a Stop would tie; the turn under way is the one whose hooks have not been heard.
        rig.Clock.AdvanceTo(new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero).UtcTicks);
        var task = rig.HostedTask();
        rig.Listed();
        rig.ServerBusy = id => id == SessionId;
        bool InTurn() => rig.TaskOf(task.Id) is var now && rig.Actions.InTurn(now, now.Sessions.Single());

        Assert.True(InTurn());

        rig.Tasks.TurnEnded(SessionId);
        rig.Clock.AdvanceBy(ClaudeRunning.HostedStopSettles.Ticks);
        Assert.False(InTurn());

        rig.CommentOnItsWay = true;
        Assert.True(InTurn());
        rig.CommentOnItsWay = false;

        // A turn whose prompt hook was lost, or one another Stop hook continued: only the transcript shows it runs.
        rig.TranscriptOver = false;
        Assert.True(InTurn());
    }
}
