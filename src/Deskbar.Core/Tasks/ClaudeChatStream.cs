using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// ONE STREAM FROM TWO SOURCES: A TASK'S COMMENTS (the board's) AND ITS SESSION'S TRANSCRIPT (ClaudeChat). The page draws the
// owner's messages, Claude's messages, Claude's runs of steps and the thread's comments in one column, newest at the bottom,
// above the comment box. This is the pure part: which transcript items count, and in what order they go with the comments.
// Plan: notes/tasks-inbox-steps-plan.md, section 1.
//
// THE RULE AGAINST SHOWING ONE THING TWICE, in a line: a comment is always drawn from the board, and a transcript item is
// drawn only when it is not something Deskbar itself put into the session. No text is compared between the two sources.
// How a comment gets into a session and what the transcript then holds (the plan's table):
//   * a running session with a live waiter is handed the comment by its Stop hook: the transcript line is a "user" line
//     whose origin is "task-notification", which ClaudeChat never shows (measured in three real task transcripts,
//     2026-11-26). Nothing to drop here.
//   * a session that is not running is resumed with the comment as its prompt. That line is a plain human prompt that
//     starts "Deskbar: the user commented on your task ..." (SessionBriefing.Commented). It is the one that WOULD be drawn
//     twice, so it is dropped here, by the same test the app already uses to tell Deskbar's own prompts from the owner
//     typing (SessionBriefing.DeliveredByDeskbar: a comment, the manager's comment, a reevaluate request, a stalled-task
//     ask, the keeper's "Continue from where you left off"). NOT measured against a real transcript: no such line was found
//     on this machine, and nobody resumed a session to make one. The rule follows the code that writes the prompt, and a
//     test builds the line from that code's own text. A miss would show a comment twice and lose none.
//   * a session's first message, "Deskbar task <id>: <title> ... Join this task" (ClaudeStart.FirstMessage), is Deskbar's too
//     and is dropped: the thread already says when a session joined.
//   * what the owner types into the session's own terminal is a human prompt without those openings and stays: it is not a
//     comment, so the board does not have it.
//   * Claude's `task comment` is a shell step whose text sits in the command's input, which a step never shows; the board's
//     comment is the bubble. The step itself is housekeeping and is dropped (next).
//
// A KEEP-WARM ROUND IS ONE SMALL LINE (task 86b48f4a): ClaudeChat turns its prompt into a KeptWarm marker and swallows
// Claude's "OK", and Build folds rounds in a row into one line (FoldRounds), drawn dim and centred like the other markers.
//
// DESKBAR'S OWN HOUSEKEEPING STEPS ARE LEFT OUT (the owner's ruling, 2026-11-26): a call of the `deskbar.cmd task ...` shim
// (ChatStep.Housekeeping). A run that holds only such steps is not drawn at all; a run with other steps keeps them and its
// Id, so the page matches it with the one it drew before.
public static class ClaudeChatStream
{
    /// <summary>How many of the session's items the page draws first, and how many more each press of "N earlier" adds. Comments are not counted.</summary>
    public const int MaxDrawn = 60;

    /// <summary>
    /// The transcript items the page may draw: without Deskbar's own prompts, without housekeeping steps, and without a
    /// run those steps leave empty. Order and every other item stay as they are.
    /// </summary>
    public static IReadOnlyList<ChatItem> Visible(IEnumerable<ChatItem> items) =>
        items
            .Where(item => item is not ChatMessage { Role: ChatRole.User } message || !DeliveredByDeskbar(message.Text))
            // The manager's echo of a page message (task fa99f981, ManagerSession.WithoutEcho) sits right under the stored
            // bubble with the same words, so the page drops it; a reply that held nothing else is not drawn at all. Every
            // session's echo of what woke it (task 0a2ec478, WakeEcho) goes the same way: the comment is on the page already.
            .SelectMany(item => item is ChatMessage { Role: ChatRole.Claude } reply && ManagerSession.WithoutEcho(reply.Text) is var shown && shown != reply.Text
                ? shown.Trim().Length > 0 ? new ChatItem[] { reply with { Text = shown } } : []
                : new[] { item })
            .Select(item => item is ChatSteps run && run.Steps.Any(s => s.Housekeeping) ? run with { Steps = run.Steps.Where(s => !s.Housekeeping).ToList() } : item)
            .Where(item => item is not ChatSteps { Steps.Count: 0 })
            .ToList();

    // NO REPLY IS FOLDED (task 070a39d9, "let's get rid of folded responses for good"). Claude's reply after a `task ask`
    // was once folded to one dim line with Show (PR 903, tasks 283c3505 and 17facd3c), since it mostly said the question
    // again. The fold hid replies worth reading, so it is gone and every message is shown as written. The repeat itself is
    // met at the source instead: since PR 922 the ask's reply tells the session to end its turn without a closing report.

    /// <summary>Whether a user message is one Deskbar wrote (a comment delivered by a resume, a request, the first message).</summary>
    internal static bool DeliveredByDeskbar(string text) =>
        SessionBriefing.DeliveredByDeskbar(text) || text.TrimStart().StartsWith("Deskbar task ", StringComparison.Ordinal)
        // A message from the manager's page that a resume delivered as a prompt (task 6c4c067f): the page draws the
        // stored copy (ManagerRecord.Messages), so the transcript's would be the same bubble twice.
        || text.TrimStart().StartsWith(ManagerSession.PageMessageOpening, StringComparison.Ordinal);

    /// <summary>
    /// The page's stream: <paramref name="items"/> (ClaudeChat's, any order of kinds, in file order) and the thread's
    /// <paramref name="comments"/> (each a key the page knows its element by, and its time) in one list. Items keep the file's
    /// order; each comment goes before the first item that is later than it, and a comment wins a tie. An item with no time
    /// counts as the moment of the item before it. Comments after the last item go last.
    /// </summary>
    /// <param name="earlierCommentsFolded">
    /// The thread shows only its latest comments and folds the rest behind "N earlier comments". Then the transcript items
    /// older than the oldest shown comment fold with them, or a long session would drown the three comments in its history.
    /// </param>
    public static StreamView Build(IEnumerable<ChatItem> items, IReadOnlyList<StreamComment> comments, bool earlierCommentsFolded, int maxDrawn = MaxDrawn)
    {
        var ordered = comments.OrderBy(c => c.At).ToList();
        var keyed = KeyedByTime(Visible(items));
        if (earlierCommentsFolded && ordered.Count > 0)
            keyed = keyed.Where(k => k.Key >= ordered[0].At).ToList();

        // THE CAP IS ON THE SESSION'S ITEMS ALONE (tester finding M2): every comment given is always in the stream, so an old
        // comment never falls off the page behind the cut. The last `maxDrawn` items stay; a comment older than the first
        // of them goes before it, in its place by time.
        var earlier = Math.Max(0, keyed.Count - Math.Max(1, maxDrawn));
        keyed = keyed.Skip(earlier).ToList();

        var entries = new List<StreamEntry>();
        var next = 0;
        foreach (var (key, item) in keyed)
        {
            for (; next < ordered.Count && ordered[next].At <= key; next++) entries.Add(new StreamEntry(ordered[next].Key, ordered[next].At, null));
            entries.Add(new StreamEntry(item.Id, key, item));
        }
        for (; next < ordered.Count; next++) entries.Add(new StreamEntry(ordered[next].Key, ordered[next].At, null));

        return new StreamView(FoldRounds(entries), earlier);
    }

    /// <summary>
    /// KEEP-WARM ROUNDS IN A ROW ARE ONE LINE (task 86b48f4a, "let's hide them from deskbar chat; say ping received in small
    /// text"). A task that waits a night gets a round about every fifty minutes, so six single lines would still crowd the
    /// chat. Neighbouring KeptWarm markers on one local day fold into the LAST of them: its key and time (so the line sits
    /// where the newest round came, and a new round simply replaces the line), the rounds counted, and the first one's time
    /// kept in Since. Anything between two rounds (a comment, a message, a step) keeps them apart, and so does midnight, as
    /// the page draws a day line there.
    /// </summary>
    internal static IReadOnlyList<StreamEntry> FoldRounds(IReadOnlyList<StreamEntry> entries) =>
        entries.Aggregate(System.Collections.Immutable.ImmutableList<StreamEntry>.Empty, (kept, entry) =>
            kept.Count > 0
            && kept[^1].Item is ChatMarker { Kind: ChatMarkerKind.KeptWarm } before
            && entry.Item is ChatMarker { Kind: ChatMarkerKind.KeptWarm } now
            && kept[^1].At.ToLocalTime().Date == entry.At.ToLocalTime().Date
                ? kept.SetItem(kept.Count - 1, entry with
                {
                    Item = now with { Rounds = before.Rounds + now.Rounds, Since = before.Since.HasValue ? before.Since : before.At },
                })
                : kept.Add(entry));

    // Each item with the moment it sorts by: its own time, else the previous item's, else the very start.
    static List<(DateTimeOffset Key, ChatItem Item)> KeyedByTime(IEnumerable<ChatItem> items)
    {
        var last = DateTimeOffset.MinValue;
        return items.Select(item =>
        {
            if (item.At.HasValue) last = item.At.Value;
            return (last, item);
        }).ToList();
    }
}

/// <summary>A comment as the merge knows it: the key of the element the page drew for it, and when it was written.</summary>
public sealed record StreamComment(string Key, DateTimeOffset At);

/// <summary>One place in the stream: a comment (<see cref="Item"/> null; <see cref="Key"/> is the comment's key) or a transcript item.</summary>
public sealed record StreamEntry(string Key, DateTimeOffset At, ChatItem? Item)
{
    public bool IsComment => Item is null;
}

/// <summary>The stream to draw and how many entries before it fold behind "N earlier".</summary>
public sealed record StreamView(IReadOnlyList<StreamEntry> Entries, int Earlier);

/// <summary>
/// Where a task's transcript is read from, and in what state its session is (ClaudeChatSource.Choose).
/// </summary>
public enum ChatSourceKind
{
    /// <summary>No session, or only ones /clear replaced: the page shows its thread as before and reads nothing.</summary>
    None,
    /// <summary>A session that runs (working or idle): read and polled. <see cref="ChatSource.Path"/> is null until its file exists.</summary>
    Live,
    /// <summary>A session that has stopped and whose transcript is there: read once, no polling.</summary>
    Ended,
    /// <summary>
    /// Sessions exist and none has a transcript on this PC: one line says so. That is a record gone, or, when
    /// <see cref="ChatSource.Host"/> is set, a session that ran on a paired server and never wrote a transcript here.
    /// </summary>
    Expired,
}

/// <summary>A task's chosen transcript. <see cref="Path"/> is null for None, Expired, and a Live session that has no file yet.</summary>
public sealed record ChatSource(ChatSourceKind Kind, string? Path, string? SessionId)
{
    public static readonly ChatSource Nothing = new(ChatSourceKind.None, null, null);

    /// <summary>
    /// An Ended source whose session a comment on the task would resume (task 94b4a204): the page then says "Asleep, a
    /// comment wakes it" instead of "Session ended". Set by the task page's chooser (TasksBoard.ChatSourceOf), which knows
    /// what Choose does not: whether the session can be resumed (its folder still there, ClaudeSessions.Resumable) and
    /// whether Deskbar takes comments to sessions at all now (the Claude feature in effect). False everywhere else.
    /// </summary>
    public bool Wakes { get; init; }

    /// <summary>
    /// When the followed session LEFT THIS TASK for another one (TaskSession.MovedAt, Deskbar task 7aeaa377): the page shows
    /// its chat only up to this moment, with no working line, and says it moved on. None for every session still the
    /// task's own.
    /// </summary>
    public Maybe<DateTimeOffset> Until { get; init; }

    /// <summary>
    /// The turn the Stop button last ended on the followed session (TaskSession.StoppedTurn, task 1d876eae): the page ends
    /// that turn itself (ClaudeChatSource.Stopped), since the transcript never does. None when no stop was recorded.
    /// </summary>
    public Maybe<string> StoppedTurn { get; init; }

    /// <summary>
    /// The task the followed session moved on to, as a markdown link in a chat line (TaskService.LinkTo), when
    /// <see cref="Until"/> is set and that task is still on the board (TaskBoard.MovedTo, Deskbar task 3dba7cb0). The page's
    /// last line then names it, "This session moved on to [title](link)", so a comment's reply is one click away. Set by
    /// the task page's chooser (TasksBoard.ChatSourceOf), which has the board; None everywhere else.
    /// </summary>
    public Maybe<string> MovedToLink { get; init; }

    /// <summary>
    /// The paired server the followed session ran on (TaskSession.Host), on an Expired source only (Deskbar task 8a0fc428,
    /// "why session expired?"). A hosted session writes its transcript on that server, never here
    /// (ClaudeSessions.TranscriptOf answers None for it without looking), so once it stops the page has nothing to read and
    /// the source is Expired, although nothing expired: the record is on the other machine. The page then says where it is
    /// instead of "expired". It stays so until the transcript mirror (remote sessions design, step 6) brings it here.
    /// None for every other source, and for an Expired one whose sessions ran on this PC.
    /// </summary>
    public Maybe<Guid> Host { get; init; }

    /// <summary>
    /// <see cref="Host"/>'s machine name, as the server chips show it (TasksBoard.MachineName, "the server" when the
    /// pairing is gone). Set by the task page's chooser (TasksBoard.ChatSourceOf), which knows the pairings; None
    /// everywhere else, and wherever <see cref="Host"/> is None.
    /// </summary>
    public Maybe<string> HostName { get; init; }

    /// <summary>
    /// The session is on its way to <see cref="Host"/> and has not started there (Deskbar task 2c5aea16): SessionMover names
    /// the server on its entries before the resume is sent (TaskService.MovedTo), so from that moment Choose finds no
    /// transcript and calls the source Expired with Host set, while every step so far ran on the machine it left. The page
    /// said "This session ran on IT-PC094" while IT-PC094 was refusing the restart. With this set it says the session is
    /// moving there instead, and reads the steps it took before it left when this PC has them (an Ended source then, with
    /// Host still set). Set by the task page's chooser (TasksBoard.ChatSourceOf, from HostedStarts.ResumeTarget); false elsewhere.
    /// </summary>
    public bool Moving { get; init; }

    /// <summary>
    /// Why a <see cref="Moving"/> session has not started on its target yet: the target's last refusal of the restart, as
    /// "IT-PC094 did not start it: ..." (HostedStarts.ResumeRefusal). None before any refusal, and when not Moving.
    /// </summary>
    public Maybe<string> MoveRefusal { get; init; }
}

// WHICH SESSION'S TRANSCRIPT A TASK'S PAGE FOLLOWS. One session, the same one a comment goes to (CommentWake.PlanFor) and a
// double-click opens (TaskViews.SessionToGoTo): a running one first, then the one that last wrote on the thread, then the
// newest joined (SessionRank, Deskbar task 34de1617; `comments`, none for the manager's page); a session /clear replaced
// (TaskSession.Replaced) is over and its id lives on in the new one, so it is skipped. Running is the LISTED state
// (Working or Idle, TaskViews.SessionList), the one the thread's session lines show.
//
// A SESSION THAT MOVED TO ANOTHER TASK (TaskSession.Moved, Deskbar task 7aeaa377) comes last and never counts as running:
// it runs for that other task. It is still followed when the task has nothing better, since what it did here is the
// task's own history, but only up to the move (ChatSource.Until): on 2026-12-02 a plan task's page showed a whole day of
// another task's ecom-briefs chat from a session that had been on the plan task for two minutes.
//
// A running session whose file is not there yet is still the one to follow: a session that has just started writes its
// transcript with its first turn ("never cache a lookup failure that can succeed later", CLAUDE.md), so it is Live with no
// path, and the page looks again at its next poll instead of calling it expired.
public static class ClaudeChatSource
{
    public static ChatSource Choose(IReadOnlyList<TaskSession> sessions, Func<TaskSession, SessionState> stateOf, Func<TaskSession, Maybe<string>> pathOf,
        IReadOnlyList<TaskComment>? comments = null)
    {
        var candidates = sessions.Where(s => !s.Replaced)
            .Select(s => (Session: s, State: stateOf(s)))
            .OrderByDescending(x => Running(x.Session, x.State))
            .ThenBy(x => x.Session.Moved)
            .ThenByLastWord(x => x.Session, x => Running(x.Session, x.State), comments ?? [])
            .ToList();
        if (candidates.Count == 0) return ChatSource.Nothing;
        foreach (var (session, state) in candidates)
        {
            var live = Running(session, state);
            if (pathOf(session).TryGetValue(out var path))
                return new ChatSource(live ? ChatSourceKind.Live : ChatSourceKind.Ended, path, session.Id)
                    { Until = session.MovedAt, StoppedTurn = session.StoppedTurn };
            if (live) return new ChatSource(ChatSourceKind.Live, null, session.Id) { StoppedTurn = session.StoppedTurn };
        }
        // No transcript for any of them. The one the page would have followed (the first in rank) says why: a session that ran
        // on a paired server keeps its record there (ChatSource.Host, Deskbar task 8a0fc428), anything else has lost it.
        return new ChatSource(ChatSourceKind.Expired, null, null) { Host = candidates[0].Session.Host };
    }

    /// <summary>
    /// What the page shows of a session that moved to another task (<see cref="ChatSource.Until"/>, Deskbar task 7aeaa377):
    /// its chat up to the move, in the transcript's own order, so the first item past the moment ends it (an item with no
    /// time stays only before that), and no turn or to-do list, which are the other task's now. Unchanged with no moment.
    /// </summary>
    public static ChatUpdate Cut(ChatUpdate update, Maybe<DateTimeOffset> until) =>
        until.HasValue
            ? update with
            {
                Items = update.Items.TakeWhile(item => item.At.Map(at => at <= until.Value).GetValueOrDefault(true)).ToList(),
                Progress = ChatProgress.None,
            }
            : update;

    /// <summary>
    /// A turn the Stop button ended, ended on the page too (task 1d876eae). `claude stop` kills the process mid-turn and the
    /// bare resume after it writes no line that ends the turn: measured on 2026-12-14 over this machine's transcripts of
    /// sessions with a TaskSession.StoppedTurn, the file goes on from the stopped entry (a tool call, here) with only
    /// bookkeeping lines (cost-state, last-prompt, tools-used), no tool result and no "[Request interrupted by user]". So the
    /// chat kept the turn open, and the page of a live, idle session said "Working · running git diff..." for good. When the
    /// transcript's last entry is still the stopped one (ChatProgress.LastTurn equals <paramref name="stoppedTurn"/>), the
    /// turn is over: no working line, and each step still without a result is Stopped instead of running. Any later entry
    /// (the next comment's prompt) means a new turn, and the update is left as it is. Unchanged with no stopped turn.
    /// Only the stopped turn's own steps change (from the turn's start, ChatProgress.Since, on; the newest run when either
    /// time is missing): a step left without a result by an older turn keeps its "no result".
    /// </summary>
    public static ChatUpdate Stopped(ChatUpdate update, Maybe<string> stoppedTurn)
    {
        if (stoppedTurn.HasNoValue || update.Progress.LastTurn != stoppedTurn) return update;
        var since = update.Progress.Since;
        var newest = update.Items.LastOrDefault(item => item is ChatSteps);
        bool OfTurn(ChatSteps run, ChatStep step) =>
            step.At.HasValue && since.HasValue ? step.At.Value >= since.Value : ReferenceEquals(run, newest);
        return update with
        {
            Items = update.Items.Select(item => item is ChatSteps run && run.Steps.Any(s => !s.Done && !s.Stopped && OfTurn(run, s))
                ? run with { Steps = run.Steps.Select(s => !s.Done && OfTurn(run, s) ? s with { Stopped = true } : s).ToList() }
                : item).ToList(),
            // `claude stop` ends the session's own background jobs with its process (ClaudeSessions.StopTurn), and the bare
            // resume writes no line that retires them, so the background card would go on listing them as running.
            Progress = update.Progress with { Working = false, Background = [] },
        };
    }

    // Running for this task: listed as working or idle, and not a session that moved to another task (see the header).
    static bool Running(TaskSession session, SessionState state) =>
        !session.Moved && state is SessionState.Working or SessionState.Idle;
}
