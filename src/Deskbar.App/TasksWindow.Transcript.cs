using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// CLAUDE'S MESSAGES AND STEPS ON A TASK'S INBOX PAGE (the window's side). Plan: notes/tasks-inbox-steps-plan.md.
//
// The page's thread gets one more kind of entry among its comments: what the task's session said and did, read from its
// transcript (ClaudeChat) and drawn as bubbles and folded blocks of steps (ChatStreamPanel). Four small hooks tie this to
// the rest of the window, each one line: Thread draws its comments through ChatStreamFor; DrawInboxPage calls FollowTranscript
// before it builds the page and StopTranscript when the page is gone (and LeaveInboxPage when the view leaves); CloseForGood
// stops it too.
//
// A TASK WITH NO SESSION, OR A WINDOW BUILT WITHOUT `TranscriptOf` (the tests, an old copy), DRAWS ITS THREAD EXACTLY AS BEFORE:
// ChatStreamFor then returns today's ChatThread.WithDays list. Only a task that has a session to read gets the stream, and
// then the comments are inside it, ordered by time with the session's items.
//
// THE STREAM SURVIVES THE PAGE. The page is rebuilt whenever the board changes, and the transcript's items are not rebuilt
// with it: the same ChatStreamPanel is moved into the new page (SetComments swaps in the freshly drawn comments), so the
// open step blocks, a half-selected message and the layout of sixty bubbles are kept and a rebuild costs a few milliseconds
// instead of drawing every bubble again (measured, see ChatStreamPanelTests).
public partial class TasksWindow
{
    InboxTranscript? transcript;
    ChatStreamPanel? stream;
    Guid? streamTask;
    readonly ChatStreamState streamState = new();

    /// <summary>For the tests: a timer in place of the poll's own (a one-shot, as FakeTimers.Start).</summary>
    internal Func<TimeSpan, Action, IDisposable>? TranscriptTimer { get; set; }

    /// <summary>For the tests: the reader a poll makes, in place of ClaudeChatReader's.</summary>
    internal Func<Func<string, ChatUpdate>>? TranscriptReader { get; set; }

    /// <summary>For the tests: reads run at once on the calling thread instead of on the thread pool.</summary>
    internal bool TranscriptInline { get; set; }

    /// <summary>For the tests: the poll, null until a page with a session has been drawn.</summary>
    internal InboxTranscript? TranscriptPoll => transcript;

    /// <summary>For the tests: the stream the page draws, null when the page has none.</summary>
    internal ChatStreamPanel? StreamShown => stream;

    /// <summary>Where the window's trace lines go: the shared trace (ClickTrace, written only while tracing is on); the tests' own.</summary>
    internal Action<string> TraceLine { get; set; } = ClickTrace.Write;

    // A page of `task` is about to be drawn: its transcript is followed (the same task again changes nothing).
    void FollowTranscript(Guid task)
    {
        if (Actions?.TranscriptOf is not { } sourceOf)
        {
            if (ManagerOnly) TraceManagerPage("no transcript to follow: the window has no TranscriptOf yet");
            return;
        }
        if (transcript is null)
        {
            // The manager's docked page traces its source and reads (Deskbar task f5010c42: after a restart it showed the owner's
            // messages and no replies, and nothing on record said what it had read). Task pages are not traced.
            transcript = new InboxTranscript(sourceOf, TranscriptReader ?? (() => new ClaudeChatReader().Read), RunTranscriptRead,
                TranscriptTimer ?? DispatcherOnce, ApplyTranscript, ManagerOnly ? line => TraceLine(line) : null);
            // A hidden panel reads nothing; shown again with its page open it reads at once.
            IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is true) transcript?.Resume();
                else transcript?.Pause();
            };
        }
        transcript.Follow(task);
    }

    // The page is gone, the view left the Inbox or the window closes: nothing is read, nothing is kept.
    void StopTranscript()
    {
        transcript?.Stop();
        // A look again held for a press (HoldTranscriptForPress) has nothing to take in once the page is gone.
        transcriptHeld?.Dispose();
        transcriptHeld = null;
        stream = null;
        streamTask = null;
        pageTurnDrawn = null;
        placesDrawn = null;
        progressPanel?.Show(null, [], false);
        modeLineTask = null;
        ShowModeLine();
        modelLineTask = null;
        ShowModelLine();
    }

    // WHAT CLAUDE IS DOING NOW (task e89c5fa8): one panel per window, docked above the comment box by DockBottom and moved
    // into each rebuilt page like the stream, so its one-second clock and its words survive a redraw.
    ChatProgressPanel? progressPanel;

    /// <summary>For the tests: the working line and to-do card the page docks, null before a page with a session.</summary>
    internal ChatProgressPanel? ProgressShown => progressPanel;

    // The panel for the page of `task` when that page follows a session, already showing the poll's latest; null otherwise.
    ChatProgressPanel? ProgressFor(Guid task)
    {
        if (transcript is not { Task: { } followed } poll || followed != task || poll.Source.Kind == ChatSourceKind.None) return null;
        progressPanel ??= new ChatProgressPanel(Now);
        if (progressPanel.Parent is Panel old) old.Children.Remove(progressPanel);
        ShowProgress(poll);
        return progressPanel;
    }

    // The page's row carries what Deskbar is doing to a session that cannot run yet (Deskbar task 05ff383d, ClaudeWakeStep):
    // compacting or waking it. The working line says that while the transcript has no turn to show.
    void ShowProgress(InboxTranscript poll) =>
        progressPanel?.Show(poll.Latest?.Progress, poll.Latest?.Items ?? [], poll.Source.Kind == ChatSourceKind.Live,
            poll.Task is { } task ? RowFor(task)?.WakeStep : null);

    // Whether the page of `task` follows a live session whose transcript shows a turn under way: exactly when the chat's
    // working line says "Working" (ChatProgressPanel.Show, without its background card). A finished task's page then reads
    // as Claude working (task 6664f5e3, InboxTabs.WithTurnUnderWay). False while the poll follows another task or has
    // not read yet.
    bool TurnUnderWay(Guid task) =>
        transcript is { Task: { } followed } poll && followed == task && poll.Source.Kind == ChatSourceKind.Live
        && poll.Latest?.Progress.Working == true;

    // What the page now drawn took TurnUnderWay to be, for a Done task's page only; null for any other page or none.
    // ApplyTranscript compares it with the poll's newest word and redraws the page when they differ.
    bool? pageTurnDrawn;

    // The read runs on the thread pool; its result comes back through the dispatcher at Background priority, so a busy
    // window is never held up by it. A failed read is the same as a quiet one.
    void RunTranscriptRead(Func<ChatUpdate?> read, Action<ChatUpdate?> done)
    {
        if (TranscriptInline)
        {
            done(read());
            return;
        }
        var dispatcher = Dispatcher;
        System.Threading.Tasks.Task.Run(read).ContinueWith(
            finished => dispatcher.BeginInvoke(new Action(() => done(finished.IsCompletedSuccessfully ? finished.Result : null)), DispatcherPriority.Background),
            System.Threading.Tasks.TaskScheduler.Default);
    }

    // THE POLL'S NEWS WAITS FOR A PRESS ON THE PAGE TO END (ApplyTranscript, Deskbar task 929c1ed3). One look again is
    // pending at a time; it runs ApplyTranscript anew, which takes in whatever the poll holds by then, or waits again if the
    // button is still down. Released anywhere (on the page, off it, in another window), the next look finds no press.
    static readonly TimeSpan PressRecheck = TimeSpan.FromMilliseconds(100);
    IDisposable? transcriptHeld;

    /// <summary>For the tests: whether the poll's news is waiting for a press on the page to end.</summary>
    internal bool TranscriptHeldForPress => transcriptHeld is not null;

    // The left button is down on the page on show: over its scroller, or held by something inside it (a pressed link
    // captures the mouse, and the pointer may have wandered off it).
    bool PressOnPage() =>
        pageScroller is { } scroller && PressKeepsPlace.Pressing()
        && (scroller.IsMouseOver || Mouse.Captured is DependencyObject held && IsInside(held, scroller));

    static bool IsInside(DependencyObject element, Visual container) =>
        element is Visual visual ? visual.IsDescendantOf(container)
        : element is FrameworkContentElement { Parent: { } parent } && IsInside(parent, container);

    void HoldTranscriptForPress()
    {
        if (transcriptHeld is not null) return;
        if (ClickTrace.On) ClickTrace.Write("tasks window: the chat's news waits for a press on the page to end");
        transcriptHeld = (TranscriptTimer ?? DispatcherOnce)(PressRecheck, () =>
        {
            transcriptHeld = null;
            ApplyTranscript();
        });
    }

    static IDisposable DispatcherOnce(TimeSpan after, Action then)
    {
        var timer = new DispatcherTimer { Interval = after };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            then();
        };
        timer.Start();
        return System.Reactive.Disposables.Disposable.Create(timer.Stop);
    }

    // The poll has something new for the page: the stream takes it in place. A page that sits at its end stays at its end
    // (a chat follows its newest), one scrolled up keeps its place, since the new entries are added below the view.
    void ApplyTranscript()
    {
        // THE MANAGER'S PAGE DRAWS AGAIN when its transcript appears, changes or the manager starts or stops (task 6c4c067f,
        // review): a page drawn before today's manager existed has no stream to take the items, or still holds the stream
        // of the task page it was opened over. Its signature carries the poll's source (ManagerPageSignature), so the
        // redraw builds the stream and the state words anew; the items then come in here.
        // Posted, not run here: the poll's first tick runs inside the draw that follows it (FollowTranscript), and a draw
        // inside a draw would double the page. Checked again when it runs, since that draw may have built the stream.
        if (ManagerStreamMissing())
        {
            Dispatcher.BeginInvoke(new Action(() => { if (ManagerStreamMissing()) RedrawInbox(); }), DispatcherPriority.Background);
            return;
        }
        if (stream is null || transcript is null) return;
        // NOT UNDER A PRESS (Deskbar task 929c1ed3, "sometimes a click in a task scrolls the task instead of opening the
        // link"). A link's Click comes on the release, and only while the pointer is still over it. A poll that lands
        // between the press and the release takes new steps into the stream and, on a page at its end, scrolls to the new
        // end, so the link pressed in the newest message slides up from under the pointer: no Click, and the page has
        // moved. While the left button is down on the page the poll's news waits and is taken in once it is let go, as the
        // List's redraw waits for a press (MustWait).
        if (PressOnPage())
        {
            HoldTranscriptForPress();
            return;
        }
        var scroller = pageScroller;
        // What the page is held at wins over where the scroller is now: a stream that was empty has pulled its offset to the top.
        var pinned = pageHold is { } held ? held.AtEnd : scroller is null || AtPageEnd(scroller.VerticalOffset, scroller.ScrollableHeight);
        // The page's viewport before the news, to tell below whether the docked parts moved the page (pageMovedAt).
        var viewportWas = scroller?.ViewportHeight ?? 0;
        stream.Apply(transcript.Latest?.Items ?? [], NoteOf(transcript), transcript.Source.Kind == ChatSourceKind.Live, transcript.Latest?.Progress);
        // The working line and to-do card above the box follow every page that has them, the manager's too (task 0ee8fd8a,
        // the owner: "manager working should show as do the regular tasks"; ManagerBoxArea docks it there). The Terminal
        // tab is a task page's only: the manager has its own terminal window.
        ShowProgress(transcript);
        // The mode pill on the box's tick row (task 423db406, task afeee4ef): the transcript's word on the mode, in place (TasksWindow.SessionMode.cs).
        if (!managerPage)
        {
            ShowModeLine();
            // And the model's at the row's other end (task 86347515), from the same read.
            ShowModelLine();
        }
        // A finished task's turn started or ended since its page was drawn (task 6664f5e3): the header's words and the Close
        // row follow the chat. Posted, as the manager's redraw above, since this can run inside a draw; checked again when
        // it runs. The signature carries the turn (InboxPageSignature), so the redraw is not skipped as unchanged.
        if (!managerPage && TurnChangedOnPage())
            Dispatcher.BeginInvoke(new Action(() => { if (TurnChangedOnPage()) RedrawInbox(); }), DispatcherPriority.Background);
        if (!managerPage) ApplyTerminal();
        // His comments under the working line (Deskbar task a34f181d, UNREAD COMMENTS WAIT UNDER THE WORKING LINE): a Sent
        // one is looked at now (CheckRead), so it goes into the chat as Claude takes it; and a turn that began or ended
        // since the page was drawn changes which unmarked comments wait, so the page is drawn again, posted as above.
        if (!managerPage && unreadDrawn is { } drawnUnread && inboxPage == drawnUnread.Task)
        {
            if (drawnUnread.Open && drawnUnread.Comments.Any(c => c.Mark is { Mark: CommentMark.Sent }))
                Actions?.CheckRead?.Invoke(drawnUnread.Task);
            if (UnreadChangedOnPage())
                Dispatcher.BeginInvoke(new Action(() => { if (UnreadChangedOnPage()) RedrawInbox(); }), DispatcherPriority.Background);
        }
        // A read comment's place moved with the transcript's intakes (PLACES, above): drawn again, posted as above.
        if (PlacesChangedOnPage())
            Dispatcher.BeginInvoke(new Action(() => { if (PlacesChangedOnPage()) RedrawInbox(); }), DispatcherPriority.Background);
        if (scroller is not null && pinned)
        {
            scroller.UpdateLayout();
            scroller.ScrollToEnd();
            // The docked parts under the chat changing height (the working line, the to-do card) slide a page held at its
            // end, so its buttons take their half second from now (pageMovedAt, Deskbar task 3593544c). NOT the chat
            // merely growing with new steps: that happens on about every poll while Claude works, and stamping it would
            // drop clicks on the docked box's Stop button, which does not move at all (review of the fix).
            // The answers under a question take pageSlidAt instead, as their own place does not see the page sliding
            // (TasksWindow.AnswerButtons.cs, Deskbar task fa180527).
            if (scroller.ViewportHeight != viewportWas) pageMovedAt = pageSlidAt = ClickClock();
        }
    }

    // A Done task's page is open and its chat's turn is not what the page was drawn with (pageTurnDrawn).
    bool TurnChangedOnPage() =>
        !managerPage && inboxPage is { } shown && pageTurnDrawn is { } drawn && TurnUnderWay(shown) != drawn;

    // The manager's page follows a transcript it has no stream of its own for (task 6c4c067f): none built yet, or the stream
    // still the task page's it was opened over. A source with nothing to read (None) needs none.
    bool ManagerStreamMissing() =>
        managerPage && transcript is { Task: { } followed } poll && followed == ManagerSession.PageId
        && poll.Source.Kind != ChatSourceKind.None && (stream is null || streamTask != followed);

    // The dim line at the stream's end: a session that is not running, or one whose record is gone.
    //
    // A task's session that is not running says "Asleep, a comment wakes it" (task 94b4a204, 2026-12-04, Petre picked the
    // words). It used to say "Session ended", which read as "finished for good", while the session was only between
    // turns with no process: keep-warm pings resume it now and then, and a comment on the task resumes it with the
    // comment (CommentWaker). Only where a comment would (ChatSource.Wakes, set by TasksBoard.ChatSourceOf): a session
    // whose folder is gone, or any session while the Claude feature is off, keeps "Session ended". The manager's page
    // never sets it: its box sends a message, not a comment, and how that reaches a manager with no process is the
    // manager's own business (ManagerSession).
    //
    // A session that went on to another task (ChatSource.Until, Deskbar task 7aeaa377) says so, since its chat stops at the
    // move: a comment here does not reach it (CommentWake.Chosen passes it over), and it is not "ended" either. The line
    // names and links the task it went to (ChatSource.MovedToLink, Deskbar task 3dba7cb0), where its work and any reply it
    // wrote are: the note is markdown, drawn by ChatStreamPanel with clickable links.
    static string? NoteOf(InboxTranscript poll) => poll.Source.Kind switch
    {
        // A session that ran on a paired server (ChatSource.HostName, Deskbar task 8a0fc428): its record is on that machine,
        // not gone. Read on 2026-12-13 as "expired" an hour after the session ended, which it was not. The transcript
        // mirror (remote sessions design, step 6) is what will show those steps here.
        // Unless it is only on its way there (ChatSource.Moving, Deskbar task 2c5aea16, 2026-12-13): the server is named on the
        // session before its restart is sent, and the page said "ran on IT-PC094" while IT-PC094 refused the restart. Its
        // steps so far are on the machine it left, and the page shows them (an Ended source then) when this PC has them; a
        // restart given up puts the session back there. First, since the source is Ended or Expired while it moves.
        _ when poll.Source.Moving && poll.Source.HostName.TryGetValue(out var target) =>
            $"This session is moving to {target} and has not started there yet"
            + poll.Source.MoveRefusal.Map(why => $". {why.TrimEnd('.', ' ')}.").GetValueOrDefault("."),
        ChatSourceKind.Expired when poll.Source.HostName.TryGetValue(out var machine) =>
            $"This session ran on {machine}, so its steps are kept there and not shown here.",
        ChatSourceKind.Expired => "This session's record has expired, so its steps are not shown.",
        ChatSourceKind.Ended when poll.Source.Until.HasValue => poll.Source.MovedToLink
            // Only what holds whatever else the task has: a comment never reaches a moved session (CommentWake.Chosen). Whether
            // it starts a new one depends on more than the page knows (WakePlan.StartNew), and the thread's line says so then.
            .Map(link => $"This session moved on to {link}, so a comment here no longer reaches it")
            .GetValueOrDefault("This session moved on to another task"),
        ChatSourceKind.Ended when poll.Latest is { Items.Count: > 0 } => poll.Source.Wakes ? "Asleep, a comment wakes it" : "Session ended",
        _ => null,
    };

    // The thread's comments for the page: today's chat of comments, or, for a task with a session to read, the stream that
    // holds them and the session's items together. `earlierFolded`: the thread shows only its latest comments.
    IReadOnlyList<UIElement> ChatStreamFor(TaskRowView row, IReadOnlyList<TaskCommentView> shown, bool earlierFolded)
    {
        // A comment at its place in time order: on a task's page, the question the task waits on is the live card
        // (LiveQuestionCard) and a question it no longer waits on is a past card (PastQuestionCard), else a bubble.
        // On the task's own page the element drawn last time is handed back when nothing it shows changed
        // (KeptComment, TasksWindow.PageReuse.cs), so a redraw leaves the card and the bubbles as they are.
        UIElement DrawnInTime(TaskCommentView comment, bool inStream)
        {
            var look = LiveQuestionCard(row, comment) ? CommentLook.LiveCard : PastQuestionCard(row, comment) ? CommentLook.PastCard : CommentLook.Bubble;
            return KeptComment(row, comment, look, inStream, () => look switch
            {
                CommentLook.LiveCard => CommentOf(comment, row.Id, AskCaption(row), LiveQuestionTag),
                CommentLook.PastCard => CommentOf(comment, row.Id, AskCaption(row, past: true), PastQuestionTag),
                _ => CommentOf(comment, row.Id),
            });
        }
        // Nothing waits under the working line until this page says so below (DockBottom reads it right after). Only the
        // page's own thread clears it: another thread drawn on the page meanwhile (a subtask's) must not take it away.
        if (inboxPage == row.Id)
        {
            unreadDock = ([], null);
            unreadDrawn = null;
        }
        if (inboxPage != row.Id || transcript is not { Task: { } followed } poll || followed != row.Id || poll.Source.Kind == ChatSourceKind.None)
            return ChatThread.WithDays(shown, c => DrawnInTime(c, inStream: false));
        // His comments Claude has not read yet leave the stream for the docked area under the working line (UNREAD COMMENTS
        // WAIT UNDER THE WORKING LINE, below); the rest stay, each at its place in time (StreamAt).
        var open = row.Status != TaskStatus.Closed;
        // When the session took Deskbar's words, from its own transcript (Deskbar task d62800e6, StreamAt). A comment still
        // marked sent that such a wake already took counts as read from then (Deskbar task 4851f294, Taken).
        var intakes = poll.Latest?.Progress.Intakes ?? [];
        shown = Taken(shown, intakes);
        var unread = UnreadUnderWorking(shown, poll.Latest?.Progress, poll.Source.Kind == ChatSourceKind.Live, open, HostedAtWork(row.WakeStep));
        var unreadIds = unread.Select(c => c.Id).ToHashSet();
        unreadDock = (ChatThread.Grouped(unread).Select(c => DrawnInTime(c, inStream: false)).ToList(), row.Id);
        unreadDrawn = new UnreadDrawn(row.Id, row.Comments, open, UnreadKey(row.Id, row.Comments, open));
        placesDrawn = new PlacesDrawn(row.Id, row.Comments, PlacesKey(row.Comments, intakes));
        var comments = GroupedInStream(shown.Where(c => !unreadIds.Contains(c.Id)).ToList(), poll.Latest?.Items ?? [], earlierFolded, intakes)
            .Select(c => ("comment:" + c.Id, StreamAt(c, intakes), DrawnInTime(c, inStream: true))).ToList();
        if (stream is null || streamTask != row.Id)
        {
            stream = new ChatStreamPanel(new ChatStreamDeps((ControlTemplate)FindResource("BareRichTextBox"), LinkOpener(row.Id),
                (content, name, press) =>
                {
                    var button = Flat(content, name, press, new Thickness(0), ClickIgnored);
                    button.Background = Brushes.Transparent;
                    button.Focusable = true;
                    return button;
                }, Now, streamState, Actions?.TaskOf, NewWorkspaceOpener(row.Id), RunnerOf(row.Id)), comments, earlierFolded);
            streamTask = row.Id;
        }
        else
        {
            // The page is rebuilt: the same stream moves into it.
            if (stream.Parent is Panel old) old.Children.Remove(stream);
            stream.SetComments(comments, earlierFolded);
        }
        stream.Apply(poll.Latest?.Items ?? [], NoteOf(poll), poll.Source.Kind == ChatSourceKind.Live, poll.Latest?.Progress);
        return [stream];
    }

    // A RUN OF ONE AUTHOR'S BUBBLES NAMES THE AUTHOR ONCE (task 85218923, ChatThread.Grouped), in the stream as in the plain
    // thread. In the stream two comments are one run only when no message or marker of the session's sits between them (a
    // run of steps may: task ac1ebd57), so the comments
    // are grouped stretch by stretch, in the order the stream shows them (ClaudeChatStream.Build, as Apply places them). A
    // comment and a session message never share a run; the session's messages are grouped by the stream itself
    // (ChatStreamPanel.Signs). Decided when the page is drawn: a session item that a later poll slips between two
    // comments leaves the upper one without its name until the page is drawn again.
    internal static IReadOnlyList<TaskCommentView> GroupedInStream(IReadOnlyList<TaskCommentView> shown, IReadOnlyList<ChatItem> items,
        bool earlierFolded, IReadOnlyList<DateTimeOffset>? intakes = null)
    {
        var byKey = shown.GroupBy(c => "comment:" + c.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var entries = ClaudeChatStream.Build(items, byKey.Select(p => new StreamComment(p.Key, StreamAt(p.Value, intakes))).ToList(), earlierFolded).Entries;
        var grouped = new Dictionary<Guid, TaskCommentView>();
        var stretch = new List<TaskCommentView>();
        void Close()
        {
            foreach (var comment in ChatThread.Grouped(stretch)) grouped[comment.Id] = comment;
            stretch.Clear();
        }
        // A run of steps does not end a stretch (task ac1ebd57, as ChatStreamPanel.Signs): folded it is one dim line,
        // and two comments of Petre's with only Claude's steps between them read as one run.
        foreach (var entry in entries)
        {
            if (entry.IsComment && byKey.TryGetValue(entry.Key, out var comment)) stretch.Add(comment);
            else if (entry.Item is not ChatSteps) Close();
        }
        Close();
        return shown.Select(c => grouped.GetValueOrDefault(c.Id, c)).ToList();
    }

    // UNREAD COMMENTS WAIT UNDER THE WORKING LINE (Deskbar task a34f181d, the owner: "when claude hasn't seen my message,
    // don't show it as sent; or show working above it, as is the case in vscode and native claude terminal"; he picked
    // mockup A). A comment of his that Claude has not taken into its turn is not part of the conversation yet, so it is not
    // drawn in the stream at the time he posted it, above everything Claude does after: it waits in the page's docked area,
    // below the working line and above the comment box (DockBottom), as VS Code and the terminal queue a message under
    // their spinner. Once Claude has it, the next draw puts it back in the stream at the moment Claude got it (StreamAt), so
    // what Claude did before it stays above it and Claude's answer comes after it.
    //
    // "Not read yet" is the comment's own mark (Deskbar task 3fa342e8, TaskComment.Delivery, set by CommentWaker's SENT AND
    // READ): Held (waits for the limits) and Sent (in the session's inbox or mid-turn file, not claimed) wait here; Read goes
    // back. A mark change saves the board, and the page is drawn again with it, so the move needs nothing of its own.
    //
    // One more case has no mark yet: the comment he just posted while a turn is under way, before the waker has put it
    // anywhere (it may wait for a slot or the pace). Posted after the turn began, Claude cannot have it, so it waits here
    // too instead of showing as sent for the second or the minutes until its Sent mark comes. Before a turn, or with no turn,
    // an unmarked comment stays in the stream as it always did: an old comment from before marks existed, or one on a
    // task nothing delivers to, would otherwise sit under the line for good.
    //
    // A closed task's page docks nothing: the waker stops looking at a closed task's Sent comments (CommentWaker.UnreadAll),
    // so a mark left at Sent would never move.
    (IReadOnlyList<UIElement> Elements, Guid? Task) unreadDock = ([], null);

    // What the page now drawn decided (ChatStreamFor): its task, all its comments, whether it was open, and UnreadKey's
    // words for them then. ApplyTranscript asks again with each poll's turn.
    sealed record UnreadDrawn(Guid Task, IReadOnlyList<TaskCommentView> Comments, bool Open, string Key);
    UnreadDrawn? unreadDrawn;

    // Which of a task's comments wait under the working line with the poll as it is now, as one string: part of the page's
    // redraw signature (InboxPageSignature), and what ApplyTranscript compares. Empty for a task the poll does not follow.
    // Computed from all the task's comments, the draw's and the signature's alike, so after a redraw the two agree and
    // the next poll asks for nothing.
    string UnreadKey(Guid task, IReadOnlyList<TaskCommentView> comments, bool open) =>
        transcript is { Task: { } followed } poll && followed == task && poll.Source.Kind != ChatSourceKind.None
            ? string.Join(',', UnreadUnderWorking(Taken(comments, poll.Latest?.Progress.Intakes ?? []), poll.Latest?.Progress, poll.Source.Kind == ChatSourceKind.Live, open,
                HostedAtWork(RowFor(task)?.WakeStep)).Select(c => c.Id))
            : "";

    // The signature's part for a row (InboxPageSignature).
    string UnreadKey(TaskRowView row) => UnreadKey(row.Id, row.Comments, row.Status != TaskStatus.Closed);

    // A READ COMMENT'S PLACE CAN MOVE AFTER THE PAGE IS DRAWN (Deskbar task d62800e6, review of the branch): its place comes
    // from the transcript's intakes (StreamAt), and a page drawn before its first read came back, after a restart say, or
    // before the server's mirror carried the wake line, put it at its Read mark. The stream's Apply keeps the places it
    // was given, so a poll that moves one draws the page again, as UnreadChangedOnPage does. Only comments read later than
    // posted can move, so the key holds only those, and a page with none never redraws for it.
    sealed record PlacesDrawn(Guid Task, IReadOnlyList<TaskCommentView> Comments, string Key);
    PlacesDrawn? placesDrawn;

    static string PlacesKey(IReadOnlyList<TaskCommentView> comments, IReadOnlyList<DateTimeOffset> intakes) =>
        string.Join(',', Taken(comments, intakes)
            .Where(c => c.Mark is { Mark: CommentMark.Read } read && read.At > c.At)
            .Select(c => c.Id.ToString("N") + ":" + StreamAt(c, intakes).UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    // The page's own task, followed: its read comments' places as the chat stands now.
    string PlacesKey(Guid task, IReadOnlyList<TaskCommentView> comments) =>
        transcript is { Task: { } followed } poll && followed == task && poll.Source.Kind != ChatSourceKind.None
            ? PlacesKey(comments, poll.Latest?.Progress.Intakes ?? [])
            : "";

    // The signature's part for a row (InboxPageSignature), so the redraw below is not skipped as unchanged.
    string PlacesKey(TaskRowView row) => PlacesKey(row.Id, row.Comments);

    bool PlacesChangedOnPage() =>
        !managerPage && placesDrawn is { } drawn && inboxPage == drawn.Task && PlacesKey(drawn.Task, drawn.Comments) != drawn.Key;

    // The turn moved an unmarked comment in or out since the page was drawn.
    bool UnreadChangedOnPage() =>
        !managerPage && unreadDrawn is { } drawn && inboxPage == drawn.Task && UnreadKey(drawn.Task, drawn.Comments, drawn.Open) != drawn.Key;

    // The tag of the docked list of unread comments, for the tests and the page's readers.
    internal const string UnreadDockTag = "chat-unread";

    // The unread comments of the page now drawn, for DockBottom; null when the page has none (or is another task's).
    StackPanel? UnreadDockFor(Guid task)
    {
        if (unreadDock.Task != task || unreadDock.Elements.Count == 0) return null;
        var list = new StackPanel { Tag = UnreadDockTag, Margin = new Thickness(10, 2, 10, 4) };
        AutomationProperties.SetName(list, unreadDock.Elements.Count == 1
            ? "Your comment Claude has not read yet" : $"{unreadDock.Elements.Count} comments of yours Claude has not read yet");
        unreadDock.Elements.ToList().ForEach(e => list.Children.Add(e));
        unreadDock = ([], null);
        return list;
    }

    // A hosted session at work by the server's word, its turn not yet in this PC's copy of the transcript (ClaudeWakeStep.Server).
    static bool HostedAtWork(ClaudeWakeStep? step) => step is { Server.HasValue: true };

    /// <summary>
    /// The comments with each of his still marked sent that a wake after its post already handed to the session marked read
    /// at that wake (Deskbar task 4851f294, "i think the order is wrong, my message woke it"). Every other comment as it is.
    /// </summary>
    /// <remarks>
    /// A SENT MARK CAN LAG THE TRANSCRIPT. For a session on a paired server this PC marks a comment read only when a poll sees
    /// the server's inbox empty, at least 15 s after the send (HostedStarts.ReadOnServer's ReadGrace). Until then the comment
    /// read "sent, not read yet" and waited under the working line (UnreadUnderWorking), below the very turn it had started:
    /// the working line showed above the message that woke it. A comment waiter's wake hands the session the whole inbox, so
    /// the first wake at or after the post (ChatProgress.Intakes, the session's own clock) took it. Marked read at that wake,
    /// the comment leaves the dock, goes into the stream at the wake (StreamAt) and its tick reads read. The task's store is
    /// not touched: the Read mark comes from the poll as before, and StreamAt then finds the same wake. A held comment was
    /// never handed over, and with no wake after the post (the two clocks apart, a mid-turn hand-over) nothing changes.
    /// A wake hands over only what is in the inbox at that moment, so the wake must also come after the comment was SENT,
    /// not only posted (review of the branch): a comment held, then sent with Send now, or one that waited for pace or a
    /// slot, went in after a wake that came in between, and that wake did not take it. The Sent mark is set when the send
    /// completes, which on the hosted road (HostedActSender) can be a second or two after the server's wake line, hence
    /// SentSlack. A second comment sent within that slack of a wake it missed can still be called read early; the read
    /// mark the poll brings then puts it right.
    /// </remarks>
    internal static readonly TimeSpan SentSlack = TimeSpan.FromSeconds(5);

    internal static IReadOnlyList<TaskCommentView> Taken(IReadOnlyList<TaskCommentView> comments, IReadOnlyList<DateTimeOffset> intakes) =>
        intakes.Count == 0 ? comments
        : comments.Select(c => c.Mark is { Mark: CommentMark.Sent } sent
                && intakes.Where(at => at >= c.At && at >= sent.At - SentSlack).Select(at => (DateTimeOffset?)at).Min() is { } taken
                ? c with { Mark = new CommentDelivery(CommentMark.Read, taken) }
                : c)
            .ToList();

    /// <summary>
    /// Which of the shown comments wait under the working line (see UNREAD COMMENTS WAIT UNDER THE WORKING LINE): his own,
    /// marked held or sent, or unmarked and posted after the live session's turn under way began. None on a closed task.
    /// In the order shown.
    /// </summary>
    /// <remarks>
    /// <paramref name="hostedTaking"/>: the server says its session is at work (HostedAtWork) while this PC's copy of the
    /// transcript shows no turn yet (Deskbar task 4851f294, a second screenshot: "Working · on IT-PC094" above his message
    /// still marked sent). An idle session's turn the server reports is the one its waiter's wake started, and a wake
    /// hands over the whole inbox, so his sent comments took part in it and stand in the stream above the line, not under
    /// it. Once the transcript has the turn, Taken marks them read at its wake; a held one still waits.
    /// A turn the server reports that some other wake began (a scheduled wake-up) leaves a sent comment above the line
    /// until this PC's copy shows that turn, seconds later; the comment then goes back under the line, as before.
    /// </remarks>
    internal static IReadOnlyList<TaskCommentView> UnreadUnderWorking(IReadOnlyList<TaskCommentView> shown, ChatProgress? progress,
        bool live, bool open, bool hostedTaking = false) =>
        !open ? []
        : shown.Where(c => c.Who == CommentAuthor.You && !c.IsStatus && (
                c.Mark is { Mark: CommentMark.Held }
                || c.Mark is { Mark: CommentMark.Sent } && !(hostedTaking && progress is not { Working: true })
                || c.Mark is null && live && progress is { Working: true, Since.HasValue: true } turn && c.At > turn.Since.Value))
            .ToList();

    /// <summary>
    /// Where a comment stands in the stream's time order: when Claude read it, for a comment of his marked read later than
    /// he posted it (one that waited under the working line, then went in at the moment Claude took it); else when it was
    /// posted. The bubble still shows the time he posted it, and its mark says when it was read.
    /// </summary>
    /// <remarks>
    /// THE SESSION'S OWN RECORD OF THE READ COMES FIRST (Deskbar task d62800e6, "my message was before claude's"). The Read
    /// mark is when THIS PC learned of the read, and for a session on a paired server that is a poll of the server's rows at
    /// least 15 s after the send (HostedStarts.ReadOnServer's ReadGrace): long enough for Claude to have answered already,
    /// and the comment was drawn under its own answer. <paramref name="intakes"/> are the moments the transcript shows the
    /// session taking Deskbar's words (ChatProgress.Intakes, its comment waiter's wake lines), so the first of them between
    /// the post and the Read mark is when Claude actually took it. None there (a resume's prompt, a mid-turn hand-over, the
    /// two PCs' clocks apart by more than the gap) leaves the Read mark, as before. A wake for other words in that window
    /// (a nudge) while the comment already waited in the inbox took the comment too, since a wake hands over the whole inbox.
    /// </remarks>
    internal static DateTimeOffset StreamAt(TaskCommentView comment, IReadOnlyList<DateTimeOffset>? intakes = null) =>
        comment.Mark is { Mark: CommentMark.Read } read && read.At > comment.At
            ? (intakes ?? []).Where(at => at >= comment.At && at <= read.At).Select(at => (DateTimeOffset?)at).Min() ?? read.At
            : comment.At;
}
