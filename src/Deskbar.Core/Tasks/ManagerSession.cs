using CSharpFunctionalExtensions;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tasks;

// THE PURE RULES OF THE MANAGER SESSION: a Fable background Claude Code session, opened from a bar button, that
// coordinates the user's task board. Design: docs/superpowers/specs/2026-11-25-manager-session-design.md; the claude
// flags below were measured in docs/superpowers/notes/2026-11-25-manager-session-probes.md. Nothing here starts a
// process or touches a disk, so every rule is a test; the Windows side does the starting.

/// <summary>
/// The manager Deskbar last started: its full session id and the local calendar day it was started on. The other three
/// are step 2's event wakes (ManagerWakes; docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md), optional so
/// a record saved before them still loads:
/// <list type="bullet">
/// <item><paramref name="Since"/>: events are counted from here (the start, then each wake); null until the first tick.</item>
/// <item><paramref name="Unread"/>: a wake reporting a task handed back again was delivered, and the user has not opened
/// the manager since (the button's dot; task 6a87df67).</item>
/// <item><paramref name="HandedBack"/>: the tasks already reported as handed back today, so a second one is not nudged.</item>
/// </list>
/// And the manager's own question to the user (task 61e4d143, ManagerQuestion), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="Question"/>: what the manager asked with `task ask`, shown as the manager line at the top of
/// "Waiting on you"; null while it has nothing open.</item>
/// <item><paramref name="AskedAt"/>: when it asked, for the line's age.</item>
/// </list>
/// And the manager's answer to the user's message (task 2c5de076, ManagerQuestion.AfterStop), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="Replying"/>: the user's message reached the manager and its turn has not ended yet, so the
/// turn's end is an answer to the user and not to one of Deskbar's wakes.</item>
/// <item><paramref name="Answer"/>: the answer's first line, shown as the manager line until the user opens the manager,
/// brings its window to the front or writes to it again; null while there is nothing unread.</item>
/// <item><paramref name="AnsweredAt"/>: when the turn ended, for the line's age.</item>
/// </list>
/// And the user's messages from the manager's page (task 6c4c067f, ManagerSession.WithMessage), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="Messages"/>: the newest ManagerSession.MessagesKept of them, oldest first; null for none.</item>
/// </list>
/// And the questions relayed to the user while away (task 7290502b, ManagerWakes.Relay), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="RelayedThrough"/>: when the last relay wake went out. A question asked at or before it was
/// relayed already and is not handed to the manager again; null before the first relay.</item>
/// <item><paramref name="RelayedQuestions"/>: what was relayed, by content (ManagerWakes.RelayKey: the task and a stable
/// hash of its question). A question's ask time moves without a new question (a session re-asking the same words, a
/// set-aside question restored), so the time alone would send the same question to the phone again; null for none.</item>
/// </list>
/// And the one manager job a new day reuses (task b0a3537d, ManagerStep.Reuse), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="ResumeId"/>: the full id the manager's background job is resumed by, the id its first
/// conversation had. After a /clear the conversation (SessionId) has a new id while the job keeps this one; null means
/// it is SessionId (a record from before this, or a job never cleared). See <see cref="JobId"/>.</item>
/// <item><paramref name="StartedWith"/>: the flags the job was started with (ManagerSession.StartFlags), which a resume
/// keeps for good. A new day reuses the job only while they are what this Deskbar would start with; null, unknown, so a
/// record from before this starts one new manager first.</item>
/// </list>
/// And the task the manager's question is about (task 189617bf, ManagerQuestion.SettledOnTask), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="QuestionTask"/>: the task `task ask - --task &lt;id&gt;` named, so the user's answer on THAT task
/// settles the manager line too; null for a question about no one task, which only a reply to the manager or its own
/// `task answered` clears.</item>
/// </list>
/// And when the conversation began (task 636e2394, ManagerSweep), optional for the same reason:
/// <list type="bullet">
/// <item><paramref name="Began"/>: when Deskbar started, claimed or cleared into this conversation. Since starts there
/// too but moves with every wake, so the timed sweep counts from this; null for a record from before it (the sweep then
/// counts from Since).</item>
/// </list>
/// A new day's record is a new record, so it starts without yesterday's question (or messages: a cleared or new session is
/// a new chat), whether its manager is new (StartNew, Claim) or yesterday's job cleared (Reuse).
/// </summary>
public sealed record ManagerRecord(string SessionId, DateOnly Day, DateTimeOffset? Since = null, bool Unread = false,
    IReadOnlyList<Guid>? HandedBack = null, string? Question = null, DateTimeOffset? AskedAt = null,
    bool Replying = false, string? Answer = null, DateTimeOffset? AnsweredAt = null,
    IReadOnlyList<ManagerMessage>? Messages = null, DateTimeOffset? RelayedThrough = null,
    IReadOnlyList<string>? RelayedQuestions = null, string? ResumeId = null, string? StartedWith = null,
    Guid? QuestionTask = null, DateTimeOffset? Began = null)
{
    /// <summary>
    /// The id every resume, stop and find of the manager's background job goes by: ResumeId, else SessionId. The
    /// conversation's own id (SessionId) is what the hooks, the comment waiter and the transcript go by.
    /// </summary>
    // TWO IDS SINCE THE /CLEAR (task b0a3537d, measured 2026-12-06 on claude 2.1.337 with a background probe):
    // `claude --bg --resume <job id> -- /clear` clears the conversation in the same job: the new conversation gets a new
    // id and a new transcript file, `claude agents --json` lists the row with the SAME short "id" and the new
    // "sessionId", and the job's state.json records the new one as resumeSessionId. A later bare resume by the JOB's id
    // continues the cleared conversation with the job's saved options. A resume by the NEW id instead starts a separate
    // job WITHOUT those options (the probe's saved haiku came back as the default model), so a resume must never use it.
    public string JobId => ResumeId ?? SessionId;

    /// <summary>The job's short id, as `claude agents --json` lists it in "id" and `claude stop` takes it.</summary>
    public string JobShortId => JobId[..Math.Min(8, JobId.Length)];

    // A record compares by its list's CONTENTS, not the list's reference, so a record loaded from state.json equals the
    // one saved, and ManagerWaker can tell a changed record from the same one to skip a needless save.
    public bool Equals(ManagerRecord? other) =>
        other is not null && SessionId == other.SessionId && Day == other.Day && Since == other.Since
        && Unread == other.Unread && (HandedBack ?? []).SequenceEqual(other.HandedBack ?? [])
        && Question == other.Question && AskedAt == other.AskedAt
        && Replying == other.Replying && Answer == other.Answer && AnsweredAt == other.AnsweredAt
        // The page messages (task 6c4c067f) by content too, for the same reason as HandedBack.
        && (Messages ?? []).SequenceEqual(other.Messages ?? [])
        // Task 7290502b: the relay's mark, so a relay wake's record is saved.
        && RelayedThrough == other.RelayedThrough && (RelayedQuestions ?? []).SequenceEqual(other.RelayedQuestions ?? [])
        // Task b0a3537d: the job a new day reuses, so a cleared manager's record is saved.
        && ResumeId == other.ResumeId && StartedWith == other.StartedWith
        // Task 189617bf: the task the question is about, so a question tied to one (or untied) is saved.
        && QuestionTask == other.QuestionTask
        // Task 636e2394: when this conversation began, so a sweep's fresh record is saved.
        && Began == other.Began;

    public override int GetHashCode() =>
        HashCode.Combine(HashCode.Combine(SessionId, Day, Since, Unread, (HandedBack ?? []).Count, Question, AskedAt),
            Replying, Answer, AnsweredAt, (Messages ?? []).Count, RelayedThrough, (RelayedQuestions ?? []).Count,
            HashCode.Combine(ResumeId, StartedWith, QuestionTask, Began));
}

/// <summary>
/// One message the user wrote to the manager on its page in the tasks panel (task 6c4c067f, spec
/// docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md). Kept on the day's ManagerRecord so the page can draw it
/// as the user's bubble: a message delivered through the manager's waiter is a "task-notification" line in the transcript,
/// which the chat never shows, so the transcript alone would lose it.
/// </summary>
/// <param name="FromDeskbar">Deskbar task e9aff00f: written by Deskbar, not the user (the merge loop's card, MergeLoop, and
/// the reply its Run here run makes): the page draws it as Deskbar's bubble, never as the user's.</param>
public sealed record ManagerMessage(Guid Id, DateTimeOffset At, string Text, bool FromDeskbar = false);

/// <summary>What a click on the manager button should do.</summary>
public abstract record ManagerStep
{
    /// <summary>The manager is alive and listed: open a window on it.</summary>
    public sealed record Attach(ClaudeAgent Agent) : ManagerStep;

    /// <summary>Today's manager exists but is not running: wake it, under its own id, with its saved options.</summary>
    public sealed record Resume(string SessionId) : ManagerStep;

    /// <summary>Start a fresh manager; stop the named stale one first, when there is one.</summary>
    public sealed record StartNew(Maybe<ClaudeAgent> StopFirst) : ManagerStep;

    /// <summary>
    /// A new day's manager made from yesterday's job (task b0a3537d): stop it when it runs (<paramref name="StopFirst"/>),
    /// resume it by <paramref name="JobId"/> with /clear, then give the cleared conversation its first turn.
    /// <paramref name="Conversation"/> is the job's conversation before the clear, as the list shows it, and
    /// <paramref name="StartedWith"/> the flags the job was started with, which the cleared record keeps: the job runs
    /// with them whatever the settings say by the time the clear is done.
    /// </summary>
    public sealed record Reuse(string JobId, string Conversation, Maybe<ClaudeAgent> StopFirst, string StartedWith) : ManagerStep;

    /// <summary>
    /// A manager runs in the manager folder that is not the stored one (a start whose session was not listed in time
    /// stored nothing): record it as today's and open a window on it, never start another beside it.
    /// </summary>
    public sealed record Claim(ClaudeAgent Agent) : ManagerStep;
}

public static class ManagerSession
{
    public const string FolderName = "manager";
    public const string Name = "Deskbar manager";
    public const string BriefingFile = "manager-briefing.md";

    /// <summary>The manager's window title, `Deskbar manager · Claude`, by which its window is found and told apart.</summary>
    public static string WindowTitle => ClaudeStart.AttachTitle(Name);

    /// <summary>
    /// Whether a window is the manager's: a Claude session window (<see cref="ClaudeStart.IsSessionWindow"/>, a Windows
    /// Terminal window Deskbar opened) titled <see cref="WindowTitle"/>.
    /// </summary>
    //
    // THE MANAGER'S WINDOW SET APART (task f171bca6, Petre: "manager terminal window should have a special icon and ring
    // and everything and should be pinned to the deskbar, like tasks", then from the choices offered: pinned to every
    // desktop, a violet icon, a violet ring, and a glow while it asks). Everything that treats this window differently
    // asks here, so the icon (IconCache), the ring (FocusRings.WithManager), the glow (FloatingBar.Glows) and the pin
    // (App.PinManagerWindow) cannot disagree about which window it is.
    //
    // By the title, for the reason IsSessionWindow gives: Windows Terminal draws every window from one process, so the
    // title is all that tells this window from a task's. The "Deskbar Claude" profile keeps it fixed. A second tab opened
    // in the window takes the title with it, and the window then stops being the manager's, which is right: it shows
    // that tab. A task cannot take the title: a task's window carries its task's id before " · Claude"
    // (ClaudeStart.AttachTitle(string, Guid), task 8d3cb8a2). Only a window an older build opened on a task titled
    // exactly "Deskbar manager" had it, and ClaudeTaskActions.OnTask never takes the manager's window for a task.
    public static bool IsWindow(string? processPath, string? title) =>
        ClaudeStart.IsSessionWindow(processPath, title) && (title == WindowTitle || AssistantMarkOf(title).HasValue);

    // A PROJECT ASSISTANT'S NAME AND WINDOW (step 2 of the project assistant design). Each assistant is named for its
    // project and carries the project's short id, "Deskbar Gepha assistant 0f8fad5b": the name is what the phone app lists
    // (--remote-control) and what its terminal window is titled ("... · Claude"). The id, not only the name (review of the
    // plan): a window keeps the title it opened with, so a project renamed since is still found by its id, and two
    // projects whose names differ only in case are told apart. Every check that treats the manager's window differently
    // (icon, ring, glow, pin) asks IsWindow, which takes any assistant's; a check about ONE assistant (in front, seen)
    // compares AssistantMarkOf with that project's.

    /// <summary>An assistant's name: "Deskbar {project} assistant {short id}" (see above).</summary>
    // The project's name cut to 40 characters (review finding): ClaudeStart.AttachTitle cuts a window's text at 80, and the
    // short id at the end must survive it.
    public static string AssistantName(string project, Guid id) =>
        $"Deskbar {(project.Length > 40 ? project[..40].TrimEnd() : project)} assistant {AssistantMark(id)}";

    /// <summary>The short id an assistant's name and window title end with.</summary>
    public static string AssistantMark(Guid id) => id.ToString("N")[..8];

    /// <summary>The window title of an assistant's terminal (<see cref="AssistantName"/> and the Claude suffix).</summary>
    public static string AssistantWindowTitle(string project, Guid id) => ClaudeStart.AttachTitle(AssistantName(project, id));

    /// <summary>The short id in an assistant's window title, none for any other title.</summary>
    public static Maybe<string> AssistantMarkOf(string? title) =>
        title is not null && title.StartsWith("Deskbar ", StringComparison.Ordinal)
        && AssistantTitle.Match(title) is { Success: true } match ? match.Groups[1].Value : Maybe<string>.None;

    static readonly System.Text.RegularExpressions.Regex AssistantTitle =
        new($" assistant ([0-9a-f]{{8}}){System.Text.RegularExpressions.Regex.Escape(ClaudeStart.AttachTitle(""))}$");

    // A verbatim quote of the user in a manager comment starts with this marker, so a reader can tell the user's own
    // words from the manager's summary. The spec's "Petre says:" written for every user, since the text ships to them.
    public const string QuoteMarker = "The user says:";

    // A MANAGER COMMENT THAT RELAYS THE USER (task de3fbdb6, the user: "manager couldn't wake this up, why not?", then
    // "both?" to the fix offered). Measured 2026-11-29 21:26: the user told the manager "tell personalized health agents
    // to rebase their prs", the manager wrote that to a task opening with QuoteMarker, and the usage pace held it as one
    // of Deskbar's own messages (CommentWaker's HELD FOR A SLOT) until the user typed on the task himself eleven minutes
    // later. A comment that opens with the marker carries the user's own words, verbatim (the briefing forbids a
    // paraphrased quote), so CommentWaker delivers it as the user's own act: past the pace and the usage limit's hold,
    // as his comment on that task would go. Only the opening counts, so a summary that quotes him further down stays the
    // manager's and waits for a slot. One thing his comment does that the relay does not (task 7b445bda): it never lifts
    // a task he held (`task hold`); only his own comment or Start anyway does, so a relay waits for the hold to go.
    public static bool RelaysUser(string markdown) => markdown.TrimStart().StartsWith(QuoteMarker, StringComparison.Ordinal);

    // What the task verbs answer when the caller is the manager and the verb would end a task: delete, close with
    // --anyway or --stop-claude, `status <id> done|closed`, `repeat <id> off` and the session form `done`.
    public const string Refusal = "The manager coordinates; it does not delete or finish tasks, and closes only a Done task with task close <id>. Ask the user.";

    // THE MANAGER CLOSES A TASK THAT IS ALREADY DONE (task a2e7022d; the user told the manager "close all tasks that are
    // done", was refused, and answered "allow it"). Closing a Done task finishes nothing: a session marks Done only after
    // its merge and deploy (the briefing's order), or the user did by hand, so the close only clears the line off the
    // board, which is what the user asked the manager for. Everything that ends work stays the user's: deleting, setting
    // Done or Closed, `--anyway` past the unfinished guard, `--stop-claude`. So the plain `task close <id>` is allowed
    // from the manager's folder for a task whose status is Done, and the board's own close rules (an open subtask first)
    // still hold. The briefing allows it only on the user's word; the shim cannot know who asked, so that part is the
    // briefing's (ManagerSession.Briefing).
    public const string CloseNotDoneRefusal = "The manager closes only a task that is Done. Ask the user.";

    // A RECURRING TASK SITS DONE BETWEEN RUNS (TaskItem.IsBetweenRuns, open and Done or Backlog), and a closed one is no
    // longer between runs, so closing it stops its runs, the same end `repeat <id> off` makes, which is refused to the
    // manager (recurring tasks, 0b78269e). Its Done means "this run is over", not "the work is finished", so the manager's
    // close is refused for it with this answer of its own.
    public const string CloseRecurringRefusal = "The manager does not close a recurring task: closing it stops its runs. Ask the user.";

    /// <summary>
    /// Whether the manager may close the task (see CloseNotDoneRefusal): it is Done and does not repeat. A task already
    /// closed passes too, so the board answers that it is closed, as it does for everyone.
    /// </summary>
    // A task the user pinned to the top of the Inbox is refused too (Deskbar task 5fb35a17, TaskBoard.PinnedCloseRefusal):
    // a pin says "keep this in front of me", so only the user's own close takes it away.
    public static Result MayClose(TaskItem task) =>
        task.Status == TaskStatus.Closed ? Result.Success()
        : task.Status != TaskStatus.Done ? Result.Failure(CloseNotDoneRefusal)
        : task.Repeat.HasValue ? Result.Failure(CloseRecurringRefusal)
        : task.PinnedOnTop ? Result.Failure(TaskBoard.PinnedCloseRefusal)
        : Result.Success();

    // What `task comment-edit` and `task comment-settle` answer when the caller is the manager (final review, item 1).
    // EditComment refuses only a session's comment, so without this the manager could rewrite the user's own words, and
    // the edit would count as the user's (it clears Adopted). Settling a comment folds it away, which is the user's call.
    public const string CommentRefusal = "The manager does not edit or settle the user's comments. Ask the user.";

    // What `task join` answers when the caller is the manager: it coordinates, it never owns a task.
    public const string JoinRefusal = "The manager session does not take a task of its own.";

    // Task 6a87df67: the first turn asks only for what the bar cannot show (the briefing's reporting rule), not "what
    // needs me now", which every task's own question and pull request already answer on the bar.
    public const string FirstMessage =
        "Run the overview once. Tell me only what the bar does not show: sessions that collide or duplicate each other, "
        + "work stuck on something else, one decision blocking several tasks. One line if there is none.";

    // "CURRENT TASK" IS THE TASK OPEN IN THE INBOX (task fcdf47f1; the user: "current is the task open in the inbox").
    // The user writes to the manager about "the current task" while one task's page is open in the Inbox, and the manager
    // had no way to see which: `task overview` and `task show` say nothing about the panel. So the manager's prompt hook
    // (RemoteControl.ManagerPrompted) adds this one line to the user's message, naming the task whose Inbox page was open
    // AS THE MESSAGE WAS SENT. Fixed at that moment on purpose: the user may open another task before the manager's turn
    // gets to it, and the message was written about the one they were looking at. A verb the manager would call later
    // would read the page open then, which is the wrong one in exactly that case.
    //
    // Nothing is added when no page is open (the list, another view, the panel closed), and the briefing tells the manager
    // that no line means no task was open, so it asks rather than guesses. The line carries its own meaning too, so a
    // manager still running on yesterday's briefing (it is rewritten only at a start or a resume) reads it right.
    public const string OpenTaskOpening = "Deskbar: the task open in the user's Inbox as they sent this is";

    /// <summary>
    /// The line the manager's prompt hook adds to the user's message, naming the task open in the Inbox (see above), or
    /// nothing: no task open, or a prompt that is not the user's message (a Deskbar wake, or the first message Deskbar
    /// starts the manager with).
    /// </summary>
    // A message from the manager's page (task 6c4c067f) gets none from the hook: it carries the line of the task its page
    // was opened over (PageMessage), and when a resume delivers it as a prompt the user may have opened another page since.
    public static Maybe<string> OpenTaskLine(Maybe<string> prompt, Maybe<TaskItem> open) =>
        IsUsersMessage(prompt.GetValueOrDefault(""))
        && !prompt.GetValueOrDefault("").TrimStart().StartsWith(PageMessageOpening, StringComparison.Ordinal)
            ? open.Map(task => $"{OpenTaskOpening} {task.Id.ToString()[..8]} \"{OneLine(task.Title, 80)}\". "
                               + "\"Current task\", \"this task\" or \"the open task\" in the message means this one.")
            : Maybe<string>.None;

    // THE MANAGER'S PAGE (task 6c4c067f; spec docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md). The manager
    // opens inside the tasks panel like a task's Inbox page, and what the user types in its box reaches the session the way
    // a comment reaches a task's session (its waiter, or a resume with the message). PageId stands for the manager wherever
    // the page machinery keys by a task id (the transcript poll, the chat source); no task ever has it.
    public static readonly Guid PageId = new("6d616e61-6765-7200-0000-706167650001");

    /// <summary>How many of the user's page messages the day's record keeps (WithMessage).</summary>
    public const int MessagesKept = 100;

    // The opening of a page message. It says on its own that what follows is the user's, so the manager reads it right
    // without a briefing line (the briefing is at its 40-line cap), and the chat drops it when a resume wrote it as a prompt
    // (ClaudeChatStream.DeliveredByDeskbar), since the page draws the stored copy. It holds no "Deskbar wake." prefix, so the
    // prompt hook counts it as the user's message (IsUsersMessage), as it would a line typed in the terminal.
    public const string PageMessageOpening =
        "Deskbar: the user wrote to you on your page in Deskbar. Their own words, as if typed in your terminal:";

    /// <summary>
    /// What a message from the manager's page is delivered as: the opening, the user's text, and the open-task line when a
    /// task's page was open as the manager's page was opened (OpenTaskLine), since the prompt hook, which adds that line to
    /// a typed prompt, never sees a message the waiter delivers.
    /// </summary>
    public static string PageMessage(string text, Maybe<string> openTaskLine) =>
        $"{PageMessageOpening}\n\n{text.Trim()}" + openTaskLine.Map(line => "\n\n" + line).GetValueOrDefault("");

    // THE ECHO (task fa99f981, "that deskbar in the terminal should be the comment i made, why is it just Deskbar?"). A
    // page message that reaches a running manager through its comment waiter (CommentInbox) wakes it as an asyncRewake
    // hook, and Claude Code shows the user only that hook's one-line label, ClaudeHooks.WakeSummary (WakeEcho.Label); the
    // message itself goes to the model alone. Measured in Claude Code 2.1.332: the label comes from the hook's settings
    // entry, read when the hook starts at Stop, so it cannot carry a message that arrives later, and a per-wake label from
    // the hook's own output (`{"rewakeSummary": ...}` on stdout) is honoured only for plugins from Anthropic's own
    // marketplace, never for a settings hook like Deskbar's. So the manager shows the words itself: the waiter's copy of a
    // page message asks it to open its reply with them on one quote line behind EchoMarker, and Deskbar hides that line
    // where the user already sees the message (WithoutEcho: the manager's page draws the stored bubble, the Inbox line
    // shows the answer). A resume delivers the message as a prompt, which the terminal shows as the user's own line, so
    // only the waiter's roads add the request (ByWaiter). The user picked this over typing into the terminal (2026-11-28).
    //
    // BEFORE THE FIRST TOOL CALL (task 826349ed, "deskbar in the terminal instead of the message, why?"). The first wording
    // said "begin your reply with" the line, and the manager read "reply" as its answer's text: it looked things up first
    // and wrote the echo with the answer. Measured on 2026-12-01 over every manager transcript on this machine: 117 page
    // messages came by the waiter, and in 103 of them one or more tool calls (84 of them a deskbar.cmd lookup) ran before
    // the echo, which arrived a median of about 17 s after the wake and up to 3.5 minutes after it. All that while the
    // terminal showed only "● Deskbar" and the running commands. So the request now names the tool call. An echo written
    // on its own, before the steps, is a message by itself: the page already skips an echo-only message
    // (ClaudeChatStream.Visible), and the Inbox line reads the turn's LAST message (AfterStop), which is the answer.

    /// <summary>The start of the reply line that repeats the user's page message in the manager's terminal.</summary>
    public const string EchoMarker = "> From your page:";

    /// <summary>What the waiter's copy of a page message adds, asking the manager to repeat the user's words first.</summary>
    public static readonly string EchoRequest =
        $"Deskbar's hook brought you this, so your terminal shows the user only \"{WakeEcho.Label}\", not their words, until you write "
        + "them. So write them before anything else, before your first tool call too: one line, "
        + $"\"{EchoMarker} \" followed by their words copied unchanged on that one line (their lines joined with \" / \", cut "
        + "with … after 200 characters). Then do what the message needs and answer; if your answer comes right after that "
        + "line in the same text, leave a blank line between. Deskbar hides that line on your page and in the Inbox.";

    /// <summary>
    /// A message as the comment waiter delivers it: a page message gets EchoRequest after it (once), anything else (a
    /// Deskbar wake) stays as it is.
    /// </summary>
    public static string ByWaiter(string message) =>
        message.TrimStart().StartsWith(PageMessageOpening, StringComparison.Ordinal) && !message.Contains(EchoRequest, StringComparison.Ordinal)
            ? message.TrimEnd() + "\n\n" + EchoRequest
            : message;

    /// <summary>
    /// The manager's reply without its echo at its start: the EchoMarker lines, the quote lines (">") that continue one
    /// without a blank line between (a multi-line message quoted the markdown way despite the request), and the blank lines
    /// around them. A reply that does not open with the marker is returned as it is. Several page messages claimed in one
    /// wake may give several echo lines.
    /// </summary>
    // Since task 0a2ec478 every session's wake asks for an echo too, behind WakeEcho.Marker, so both markers open one.
    public static string WithoutEcho(string reply)
    {
        if (!IsEchoStart(reply)) return reply;
        var lines = reply.Split('\n');
        // TakeWhile keeps every earlier line an echo line, so a quote line counts only straight after the marker or after
        // another quote line that continued it; a quote of the manager's own after a blank line stays.
        var echoed = Enumerable.Range(0, lines.Length)
            .TakeWhile(i => lines[i].Trim().Length == 0 || IsEchoStart(lines[i])
                            || IsQuote(lines[i]) && i > 0 && (IsEchoStart(lines[i - 1]) || IsQuote(lines[i - 1])))
            .Count();
        return string.Join('\n', lines.Skip(echoed));
    }

    static bool IsEchoStart(string line) =>
        line.TrimStart() is var start
        && (start.StartsWith(EchoMarker, StringComparison.Ordinal) || start.StartsWith(WakeEcho.Marker, StringComparison.Ordinal));

    static bool IsQuote(string line) => line.TrimStart().StartsWith('>');

    /// <summary>The record with one more page message, keeping only the newest MessagesKept.</summary>
    public static ManagerRecord WithMessage(ManagerRecord record, ManagerMessage message) =>
        record with { Messages = (record.Messages ?? []).Append(message).TakeLast(MessagesKept).ToList() };

    /// <summary>
    /// The user's messages the manager's page draws: those written today on <paramref name="zone"/>'s clock, oldest first.
    /// </summary>
    // TODAY'S CHAT ONLY (Deskbar task 76925d6c; the owner, a screenshot of the page showing the day before's bubbles and
    // not the one he had just sent: "my message to manager is gone? these seem to be old messages, they shouldn't appear
    // when i open the manager"). Until today's manager exists the stored record is the day before's, and the page drew its
    // messages as if they were today's chat. A new day is a new chat (ManagerRecord's comment), so the page keeps a
    // message by the day it was WRITTEN, not by the record it sits on: yesterday's are left out, and a message sent today
    // is drawn even while it sits on yesterday's record (ManagerActions.Send puts it there until today's record exists,
    // and a busy manager of yesterday's, which a new day never stops, gets it there for good).
    public static IReadOnlyList<ManagerMessage> TodaysMessages(Maybe<ManagerRecord> record, DateOnly today, TimeZoneInfo zone) =>
        record.Map(r => (r.Messages ?? []).Where(m => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(m.At, zone).DateTime) == today).ToList())
            .GetValueOrDefault([]);

    // The user's own message, not one Deskbar typed: a wake carries the wake prefix (looked for anywhere, as
    // ManagerQuestion.AfterPrompt does), and a fresh manager's first turn is FirstMessage itself.
    public static bool IsUsersMessage(string prompt) =>
        !prompt.Contains(ManagerWakes.Prefix, StringComparison.Ordinal) && prompt.Trim() != FirstMessage;

    // A title as one line of at most `limit` characters, so a pasted paragraph cannot blow up the user's message. The cut
    // steps back one when it would split an emoji's surrogate pair, which would otherwise print as a replacement mark.
    public static string OneLine(string text, int limit) =>
        text.ReplaceLineEndings(" ").Trim() is var line && line.Length > limit
            ? line[..(char.IsHighSurrogate(line[limit - 2]) ? limit - 2 : limit - 1)].TrimEnd() + "…"
            : line;

    // The manager lives in its own folder under the state directory (so DESKBAR_APPDATA moves it too), which keeps its
    // cwd out of every repo and lets its sessions be told apart from the user's by folder alone.
    public static string FolderIn(string stateDir) => Path.Combine(stateDir, FolderName);

    // The manager folder, or anything UNDER it, by the one normal form every folder uses (short 8.3 forms, slashes,
    // trailing separators, case). A subfolder counts because the folder the pipe sees is the client's current directory,
    // and Claude Code lets a session `cd` inside its own working folder without a permission rule: a manager that ran
    // `cd .claude && <shim> task close <id>` would otherwise arrive as a non-manager and skip every refusal. A sibling
    // that merely shares the prefix (`manager2`) is NOT it: the prefix must be followed by a path separator. An empty
    // manager folder matches nothing.
    public static bool IsManager(string? folder, string managerFolder, Func<string, string> longPath)
    {
        var caller = FolderPath.Normalise(folder, longPath);
        var root = FolderPath.Normalise(managerFolder, longPath);
        if (caller.Length == 0 || root.Length == 0) return false;

        // Normalise keeps a drive root's separator, so trim before adding one: "C:\" must not become "C:\\".
        var prefix = root.TrimEnd('\\') + "\\";
        return string.Equals(caller, root, StringComparison.OrdinalIgnoreCase)
               || caller.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    // THE PROJECT ASSISTANTS' FOLDERS (step 2 of the project assistant design; plan
    // docs/superpowers/plans/2026-12-16-project-assistants.md). Each project's assistant runs in a folder of its own UNDER
    // the manager folder, named by the project's id: <state>\manager\<id, 32 hex digits>. Under the root on purpose: every
    // rule that asks IsManager counts a subfolder, so each refusal the manager has (no delete, no done, no session forms,
    // the comment rules, the Done-only close) holds for every assistant with no change to the pipe. Which project a caller
    // speaks for is the first folder under the root (ProjectOf). The id, not the name, so a rename keeps the folder.
    public static string AssistantFolderIn(string stateDir, Guid project) => Path.Combine(FolderIn(stateDir), project.ToString("N"));

    /// <summary>
    /// The project whose assistant a folder belongs to: the first folder under the manager folder, read as a project id
    /// (AssistantFolderIn). None for the manager folder itself (the single manager of before), for a first folder that is
    /// no id, and for a folder outside the root. A deeper folder (an assistant that ran `cd .claude`) still counts.
    /// </summary>
    public static Maybe<Guid> ProjectOf(string? folder, string managerFolder, Func<string, string> longPath)
    {
        if (!IsManager(folder, managerFolder, longPath)) return Maybe<Guid>.None;
        var caller = FolderPath.Normalise(folder, longPath);
        var root = FolderPath.Normalise(managerFolder, longPath).TrimEnd('\\');
        var rest = caller.Length > root.Length ? caller[(root.Length + 1)..] : "";
        var first = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return Guid.TryParseExact(first, "N", out var id) ? id : Maybe<Guid>.None;
    }

    /// <summary>The listed sessions that are not the manager, so the manager never counts as a task's session.</summary>
    public static IReadOnlyList<ClaudeAgent> Others(IEnumerable<ClaudeAgent> listed, string managerFolder, Func<string, string> longPath) =>
        listed.Where(agent => !IsManager(agent.Folder, managerFolder, longPath)).ToList();

    // The start command's arguments, in the order and forms the probe notes measured:
    //  * --permission-mode auto (task 01e576f8, the user: "manager started in manual mode; should have in auto"). Auto
    //    mode's classifier runs what it judges safe and blocks the rest; a block goes back to the manager with the reason
    //    and does not prompt. After 3 blocks in a row or 20 in a session, Claude Code pauses auto mode and ASKS instead
    //    (code.claude.com/docs/en/permission-modes, read 2026-12-06), and that question reaches Deskbar's permission hook,
    //    which puts it on the manager's page as a card (RemoteControl.Permission.cs); the Claude app shows it too, through
    //    the remote control below. Approving it resumes auto mode.
    //    History: dontAsk until task 1e8c8b98 refused every command off the allow list without a prompt (103 refusals
    //    from 25 November to 4 December); that task then started it in the default mode, which Claude Code 2.1.200+
    //    calls "manual", so every such command asked. The user wanted auto from the start: Petre's words in task 1e8c8b98
    //    were "when auto blocks a permission, change the session to manual or whatever else is needed for the user to get
    //    the permission request and approve". The allow rules still run without the classifier, and the disallowed tools
    //    are still off the session's list (Edit and Write among them), so auto mode cannot make the manager edit files.
    //    A saved session keeps its mode through a resume, so a manager started in manual keeps it until the next new one
    //    (the next day's, or after the page's Clear), or until the user picks "Yes, and switch to auto mode" on its card.
    //    ONLY WHERE THE QUESTION CAN SHOW (`asks`, the review of task 1e8c8b98): the card needs "Answer Claude's permission
    //    questions in Deskbar" and the Inbox look (AppState.ClaudePermissionsInEffect, TasksInbox), the hook's own rule in
    //    RemoteControl.Permission.cs. Without them nobody sees the prompt, and a manager that asked would wait on it for
    //    good, its inbox filling behind it; so it starts in dontAsk as before and is refused instead. The mode is chosen
    //    at the start: turning the setting off later leaves the day's manager in auto mode, whose paused-auto question then shows only in
    //    the terminal and the phone app.
    //  * --allowedTools: only the shim's `task` verbs and its `report` (task c28ed674; two rules after one flag, which
    //    takes a list), by its FULL path with forward slashes. The short `deskbar.cmd`
    //    form matches but is not on Git Bash's PATH, and a `$APPDATA` spelling hits a permission prompt.
    //  * THE READS, after those two (ReadRules; task a30c951a, the user: "i want you to be able to read those figures and
    //    pretty much anything else as well ... but this session should never do the work, not because it can't, but
    //    because it shouldn't"). On 2026-11-30 and 2026-12-01 the user asked the manager why there was no usage pace and
    //    why usage reached 95%, and it could answer only from the board's status lines: `deskbar.cmd usage` had no allow
    //    rule and was refused. So the manager now reads without asking:
    //      - Read, Grep and Glob on ANY file, as bare rules (transcripts, the trace log, state.json, a repo's code). This
    //        replaced the one Read rule on the task-images folder (task d6317e51, still how a pasted picture reaches it).
    //        Read, Grep and Glob are therefore NOT in --disallowedTools: a deny rule beats every allow rule.
    //      - the shim's verbs that only read (ReadVerbs): usage and its log, the settings read back with no value, the
    //        machine-busy status, the window and workspace lists. Each is an EXACT rule, never a prefix, wherever the same
    //        verb with a value changes something: measured 2026-12-05 with `claude -p --permission-mode dontAsk` and a fake
    //        shim, `Bash(<shim> usage)` ran `usage` and refused `usage-pace off` and `usage investigate`, `Bash(<shim>
    //        machine-busy)` refused `machine-busy off`, `Bash(<shim> usage log:*)` ran `usage log --since 1d`, and
    //        `<shim> usage; <shim> task delete x` was refused whole. Bare Read, Grep and Glob rules read a file outside
    //        the session's folder in the same probe.
    //    "Never do the work" stays a rule in the briefing, not something enforced by taking reading away (the user's
    //    words above): Edit and Write are still off its list, and every other command goes to auto mode's checker (task 01e576f8).
    //  * --disallowedTools: no editing, web, agent or timer tools (Read, Grep and Glob are allowed, see the reads above); PowerShell too, because a Bash rule does not cover it
    //    and the manager would otherwise run anything through it. The timers (ScheduleWakeup, CronCreate, CronDelete,
    //    RemoteTrigger) and Workflow because nothing of the manager's runs on a timer or in the background; EnterWorktree
    //    and Artifact because it touches no repo and publishes nothing. Every name was measured to be accepted by
    //    `claude --bg` 2.1.332 and to take the tool off the session's list, deferred ones included (probe notes, "Final
    //    review probes").
    //  * SENDMESSAGE IS ALLOWED, NOT DISALLOWED (Deskbar task eeb9a59f, 2026-12-20). From 2026-11-25 (d1b58a24) it was on
    //    the disallowed list, so the manager would talk to task sessions only through task comments, which the user can
    //    read. That also took away the one road to a session Deskbar does not run: the user's Claude Duet chat, which a
    //    task session on another PC reached with SendMessage while the iam.ge assistant here found no such tool at all
    //    (ListAgents: "it is not among the tools available to you"), a launch flag and not a setting. The user: "give
    //    yourself sendmessage tool permission". So it is an allow rule now, which a dontAsk start needs to run it at all;
    //    task sessions are still reached through comments (the briefing's Messaging line says when to use which). The
    //    usage and memory investigators keep it off: they add it to their own --disallowedTools (InvestigatorDisallowedTools).
    //  * --remote-control "Deskbar manager" (task 1c9eefdf, and the voice ask in task 0f73cd0f): the manager is the one
    //    session that shows up in the Claude phone app, so Petre can talk to it away from the desk, the phone keyboard's
    //    mic included. Task sessions start with it held off (ClaudeStart.RemoteControlOff). It has to be this flag:
    //    claude ignores remoteControlAtStartup true in a project's settings and in --settings (claude 2.1.332's code,
    //    and a probe). A bare resume reattaches the bridge (probed in task 0f73cd0f), so a wake keeps it. Named after
    //    the session so the phone's list reads "Deskbar manager" rather than the machine name.
    //  * `--` before the message, so the variadic --disallowedTools does not swallow it.
    // The briefing path and shim path are parameters: both come from the user's real expanded paths at runtime. The shim
    // is the form ManagerActions.ShimCommand chose, so a path with a space arrives as its 8.3 short form, or quoted.
    // `firstMessage`: the first prompt; FirstMessage (the overview) unless the start came from a message the user wrote on
    // the manager's page (task 6c4c067f), which then is the first prompt, since the user asked something of their own.
    // `name` (step 2): an assistant's own name (AssistantName) for -n and --remote-control; the manager's otherwise.
    // `gh issue create` is allowed (step 2's nudges: a colleague's step goes to their Claude as an issue), and only that gh verb.
    public static IReadOnlyList<string> StartArguments(string briefingPath, string shimPath, string? firstMessage = null,
        bool asks = true, string? name = null) =>
    [
        // A quarter of a task session's auto-compaction window (AutoCompactWindow, below). A wake's bare resume keeps it,
        // since the daemon saved it with the start.
        "--bg", "--model", "fable", "--autocompact", AutoCompactWindow, "-n", name ?? Name, "--remote-control", name ?? Name, "--strict-mcp-config",
        // Auto where a paused auto mode's question can show (see above), dontAsk where nobody would see it.
        "--permission-mode", asks ? "auto" : "dontAsk",
        "--append-system-prompt-file", briefingPath,
        "--allowedTools", $"Bash({shimPath.Replace('\\', '/')} task:*)", $"Bash({shimPath.Replace('\\', '/')} report:*)", "Bash(gh issue create:*)",
        // SendMessage: see the bullet above; without this rule a dontAsk start would refuse every message.
        "SendMessage",
        .. ReadRules(shimPath),
        "--disallowedTools", .. DisallowedTools,
        "--", firstMessage ?? FirstMessage
    ];

    /// <summary>
    /// The start's flags without its first message (StartArguments up to the "--"), one per line: what a new day's reuse
    /// of the job compares (ManagerRecord.StartedWith, Next), since a resume keeps the flags the job was started with.
    /// </summary>
    // A NEW DAY KEEPS THE JOB ONLY WHILE ITS FLAGS ARE TODAY'S (task b0a3537d). Before it every day started a new manager,
    // so a Deskbar that changed the flags (an allow rule, a disallowed tool, the permission mode the setting picks) reached
    // the manager by the next morning at the latest. A reused job keeps its saved flags for good, so the day's first open
    // starts a new manager when they differ, which is one more entry in the phone app's list on the day Deskbar changed
    // them, and none on the other days. The briefing is not a flag: its text is rewritten before every resume (Briefed),
    // and only its path is compared.
    public static string StartFlags(string briefingPath, string shimPath, bool asks = true, string? name = null) =>
        string.Join("\n", StartArguments(briefingPath, shimPath, "", asks, name).TakeWhile(argument => argument != "--"));

    /// <summary>
    /// The shim's verbs that only read, as the text after the shim in an allow rule (StartArguments has the probe). A verb
    /// that changes something when given a value is listed bare, so its rule is exact; only a verb whose every form reads
    /// ends in ":*", which takes its flags. `task` is not here: its own rule covers all of it.
    /// </summary>
    public static readonly IReadOnlyList<string> ReadVerbs =
    [
        // The usage figures the user asked for first: the window and the week, the pace and why, and the log of each
        // reading, hold and wake. `usage investigate` and `usage alert` act, so `usage` is exact and only `usage log` takes flags.
        "usage", "usage log:*", "usage-alarm", "usage-reserve", "usage-reserve-week",
        // The machine's load and what the machine-busy hold keeps back (the overview's first two lines carry the gist).
        "machine-busy", "machine-busy status",
        // Settings read back: each sets the value when given one, so each is exact.
        "claude-max-sessions", "claude-model", "keep-warm status", "question-sound status",
        // The lists: workspaces, windows and desktops as JSON, the running build, the goals, the kept-clear screens and the help.
        "workspaces", "windows", "desktops", "version", "goal list:*", "bookmark list:*", "keep-clear", "help",
        // The team intake list (Claude inbox): bare and `list` read it; `intake add` and `intake remove` change it, so they stay out.
        "intake", "intake list",
        // The main PC (bare and `status` read it; `main-pc this` changes it, so it stays out).
        "main-pc", "main-pc status",
        // The user's Claude Duet chat (Deskbar-reports #174 and #175): the briefing's wake line reads it. Exact: an address or `off` sets it.
        "duet-chat status",
    ];

    /// <summary>The manager's read rules: one Bash rule per ReadVerbs entry on the shim's full path, then Read, Grep and Glob anywhere.</summary>
    public static IReadOnlyList<string> ReadRules(string shimPath) =>
        [.. ReadVerbs.Select(verb => $"Bash({shimPath.Replace('\\', '/')} {verb})"), "Read", "Grep", "Glob"];

    /// <summary>
    /// A Read allow rule for everything under <paramref name="picturesDir"/>, any folder despite the name: the usage investigator
    /// reads the transcripts with it and the user-wide settings let every session read task pictures (ClaudeHooks.ImagesRule).
    /// The manager was started with it on task-images until task a30c951a gave it Read everywhere (ReadRules). Claude
    /// Code matches a Windows path in its POSIX form, and an absolute rule path starts with "//": C:\a\b becomes
    /// Read(//c/a/b/**), the drive letter lower case (the form the 2026-11-29 probe allowed). A path with no drive letter
    /// keeps its own text with forward slashes after the "//".
    /// </summary>
    public static string PicturesRule(string picturesDir)
    {
        var path = picturesDir.Replace('\\', '/').TrimEnd('/');
        var posix = path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0])
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..]
            : "/" + path.TrimStart('/');
        return $"Read(/{posix}/**)";
    }

    /// <summary>The tools the manager is started without (StartArguments has the reasons; Read, Grep and Glob are allowed instead, ReadRules).</summary>
    public static readonly IReadOnlyList<string> DisallowedTools =
    [
        "Edit", "Write", "NotebookEdit", "Agent", "WebFetch", "WebSearch", "Monitor", "PowerShell",
        "ScheduleWakeup", "CronCreate", "CronDelete", "Workflow", "EnterWorktree", "Artifact", "RemoteTrigger",
    ];

    /// <summary>
    /// The usage and memory investigators' disallowed tools: the manager's, plus SendMessage. The manager may message
    /// other sessions (task eeb9a59f, StartArguments); a one-off investigation has no one to message and reports through
    /// its task, so it stays without the tool, as all three were before that task.
    /// </summary>
    public static readonly IReadOnlyList<string> InvestigatorDisallowedTools = [.. DisallowedTools, "SendMessage"];

    // THE MANAGER COMPACTS AT 100K, A QUARTER OF A TASK SESSION'S WINDOW (task 1dd62279; Petre on 2026-11-29: "manager
    // can be compacted more often than not"). Task sessions compact at ClaudeStart.AutoCompactWindow, 400K since task
    // bb2edec8 (200K before), for the reasons given there; that task left the manager at 100K on purpose. The manager
    // reads the board afresh with the shim on every turn, so older turns cost it little when they go, and its
    // conversations had reached 305K to 324K on Fable by 28 November. 100K is the least `--autocompact` takes: claude
    // 2.1.332 ran with 100000 and refused 99999 ("at least 100k"), probed the same day.
    public const string AutoCompactWindow = "100000";

    // A BARE resume and nothing else: it keeps every saved option (measured), while any flag on a resume starts a
    // forked copy under a new id. The full session id is needed for the same reason; a short one forks too.
    public static IReadOnlyList<string> ResumeArguments(string sessionId) => ["--bg", "--resume", sessionId];

    // THE NEW DAY'S CLEAR (task b0a3537d; the user: "for the manager session, prefer to resume the same session so i don't
    // have a bunch of sessions accumulating in the mobile app with a resume, then clear"). Every new manager session is a
    // new entry in the Claude phone app's list (its Remote Control session, one per job: the transcript's
    // "bridge-session" line and the job's bridgeSessionId), while a resume reattaches the same one. Measured 2026-12-06,
    // claude 2.1.337, a background probe started with --remote-control: the bare resume with "/clear" as its prompt ran
    // Claude Code's own /clear (a local command, no model turn), the conversation went on under a new id, and the
    // bridge_status line before and after the clear, and after two later resumes by the job's id, named the same
    // claude.ai session URL. A second /clear did the same. So the manager keeps one entry for good.
    // Started from Deskbar the prompt reaches claude as written; only Git Bash rewrote "/clear" into a Windows path in the
    // probe (MSYS path conversion), which is why the probe needed MSYS_NO_PATHCONV=1.
    public const string ClearPrompt = "/clear";

    /// <summary>The job resumed with Claude Code's /clear: a bare resume by the job's id with ClearPrompt after `--`.</summary>
    public static IReadOnlyList<string> ClearArguments(string jobId) => [.. ResumeArguments(jobId), "--", ClearPrompt];

    // THE PROMPT A CLICK'S RESUME CARRIES (task fdfa49d9). A resume with no prompt starts the process and takes no turn
    // (measured 2026-11-28: SessionStart, then nothing), so no Stop hook runs and the manager has no comment waiter until
    // the user types in its terminal. Every page message and wake in that gap would then need `claude stop` and a resume,
    // which closes a terminal the user attached to it (ClaudeSessions' keeper notes, task 2eeb5589). With this prompt the
    // resume takes one short turn, its Stop starts a waiter, and later messages go through the inbox as usual. A message
    // already waiting in the inbox from before the resume is handed over by that same waiter.
    public const string ResumedMessage =
        "Deskbar resumed you because your process had ended. Nothing needs doing now; answer in one short line.";

    /// <summary>The Manager button's resume: the bare resume with ResumedMessage after `--`, so it takes one turn.</summary>
    public static IReadOnlyList<string> ClickResumeArguments(string sessionId) => [.. ResumeArguments(sessionId), "--", ResumedMessage];

    // The two places the briefing names for reading (task a30c951a), spelt out in full with forward slashes: the Read tool
    // takes only an absolute path and expands neither %TEMP% nor ~, and working one out in Bash (echo %TEMP%) has no allow
    // rule, so it would ask. The trace log is ClickTrace.LogPath's file (in Deskbar.App, out of Core's reach, so built the
    // same way here); the transcripts are Claude Code's projects folder under the user's profile.
    static string TraceLog => Path.Combine(Path.GetTempPath(), "deskbar-trace.log").Replace('\\', '/');
    static string ProjectsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects").Replace('\\', '/');

    // What the manager does on a wake (its event wakes, ManagerWakes).
    static string[] ManagerWakeLines(string shim) =>
    [
        "On a Deskbar wake:",
        // UNREACHED (Deskbar task a72cc5e5, ManagerWakes.Message): no session of the task could be reached. Since
        // Deskbar-reports #168 a comment on it starts a new session, so it is nudged like the rest, not only named.
        $"- Each handed-back task not marked AGAIN: one comment ({shim} task comment <id> -) to wake its session (on an UNREACHED one it starts a new session).",
        "  If its status line says the next move is the user's, tell it to run task ask with that move.",
        "  Otherwise tell it to finish (a merged change once it is deployed) with task done, or carry on with the work.",
        "- A task marked AGAIN (its session stopped twice) gets no comment: name it to the user in one line.",
        "- Run the overview only if the wake does not tell you enough.",
    ];

    // What a project's assistant does on a wake (AssistantWakes; the user's brief for step 2): the do-next list on the
    // project's line, a nudge for a session that stalls (a comment, the existing wake path: it never writes to a session
    // itself), and a colleague's step filed to that colleague's Claude as an issue, the user's own steps on the list.
    static string[] AssistantWakeLines(string shim) =>
    [
        "On a Deskbar wake (it lists what is new in your project), and when the user asks what else they need to do:",
        $"- Write the project's do-next list: {shim} task project-next - with a short ordered list of the user's own next steps on stdin, "
            + "e.g. \"Merge stock#792, then answer the WEB-583 question\". It shows on the project's line in their Inbox; rewrite it when it changes.",
        $"- A task that went quiet or stalls: one comment ({shim} task comment <id> -) to wake its session. If its next move is the user's, "
            + "tell it to run task ask with that move; otherwise to finish (task done once merged and deployed) or carry on. "
            + "One nudge per task a day: one that stalls again goes on the do-next list for the user instead.",
        // Deskbar task 91dbb922: the user, of an hourly check that stopped, "if that happens, can you step up?", and on the
        // check itself "Always end finished ones, and run now". Deskbar ends a finished or silent run by itself, so what
        // reaches the assistant is a run that still works or a start that cannot go. This is the one case where it may end a
        // session without being asked again, and only when the work is done or plainly stuck.
        $"- A scheduled run that did not start: read the task ({shim} task show <id>). Deskbar already ends a finished or silent run by itself, so the last one still works or could not be ended. "
            + $"If its result is already in the thread, or it plainly loops, end it and start the next: {shim} task end-sessions <id>, then {shim} task wake <id>, and say so in one comment there. "
            + "If it does real work, leave it. If you cannot fix it, tell the user what blocks it.",
        "- A step that is a colleague's, not the user's: file it to their Claude with gh issue create --repo <owner/repo> --assignee <login> --label claude, "
            + "the body complete enough to act on without asking back and ending with the line <!-- deskbar:business -->. The user's own steps go on the do-next list.",
        "- Run the overview only if the wake does not tell you enough.",
    ];

    /// <summary>
    /// The system prompt appended to the manager, short imperative lines. The shim is named by the exact full path with
    /// forward slashes, because it is what the allow rule matches; a path with a space comes as its 8.3 short form, or
    /// in double quotes when the volume has no short names (ManagerActions.ShimCommand), and is written as it came.
    /// </summary>
    // `project` (step 2 of the project assistant design): the briefing of that project's assistant. The same rules, with
    // three changes made in place so the 40 line cap holds: who it is, what its overview covers, and what it does on a
    // wake (the do-next list, nudging stalled sessions, a colleague's step filed as an issue to their Claude).
    public static string Briefing(string shim, string? project = null) => string.Join("\n", (string[])[
        project is null
            ? "You are the Deskbar manager. You coordinate the user's task board; you do not do the tasks."
            : $"You are the Deskbar assistant for the project {project}. You coordinate its tasks; you do not do them. You sleep until Deskbar wakes you or the user writes.",
        $"Call the Deskbar shim exactly as written here (full path, forward slashes, any quotes kept), never a variable or $APPDATA: {shim}",
        "Allowed:",
        // One line since task d6317e51, to make room for the pictures line under the 40 line cap. Task 42c36ad7 (the user:
        // "give yourself the ability to see load figures"): the overview opens with the machine's load and the tasks the
        // machine-busy hold keeps back (MachineLoadReport), joined onto this line for the same cap. The thresholds are the
        // user's settings, so the manager reads them and never offers to change them itself (it has no verb to).
        $"- {shim} task overview : {(project is null ? "the whole board" : "your project's tasks only")}, once per question; {shim} task show <id> : one task in full. "
            + "The overview's first two lines are the machine's load against the thresholds Deskbar holds its own work at, "
            + "and the tasks it holds for the load and how: answer why a session waits or idles from them. "
            // Deskbar-reports #37: a comment on a task whose session cannot be reached started one more session each time.
            + $"When a session does not answer or a start seems lost, run {shim} task health <id> before you comment: it says each session's state and why (without an id, every open task that needs a look).",
        $"- {shim} task comment <id> - : post a comment; the text goes on stdin.",
        // Task 61e4d143 (ManagerQuestion): the manager's one road to the user that does not wait for them to open it.
        // Task 189617bf: --task ties the question to the task it points the user at, so their answer there clears the line
        // (ManagerQuestion.SettledOnTask). Joined onto this line, under the 40 line cap.
        $"- {shim} task ask - : your own question to the user, on stdin. It shows above every task's question; a new one replaces the last. "
            + "When it sends the user to one task to answer there, add --task <id>: their answer on that task clears your question.",
        $"- {shim} task answered : clear your question once it is settled.",
        "Ask rarely: only a call no task's session can make (two tasks that look like one job, which waiting thing comes first,",
        // Task 7290502b: a task's question used to reach the phone through the manager while the user was away
        // (ManagerWakes.Relay); that wake is off since task c1c79bff (App.xaml.cs passes no away reading), so the line no
        // longer promises it. The answer line below stays: the user can still answer a task through the manager. Joined
        // onto the lines that were here: the tests cap the briefing under 40 lines.
        // Task 1b38d16d: the exception is the Duet chat (the wake line below), which carries what needs the user.
        "  a hand-back nudging did not fix). Never relay a task's own question yourself, except to the Duet chat as below.",
        "The user's message to you clears your question. If it leaves the question open, ask again. "
            + $"Their answer to a task's question you relayed goes on that task: task comment <id> - starting \"{QuoteMarker}\", their words unchanged.",
        // Task baf83d68: the user, "add that verb" and "a verb to stop the session too, to hold it rather". Both go past what
        // Deskbar decides by itself (the usage pace, the 85% reserve, the alarm's hold), so only on the user's word. Joined
        // onto this line, since the tests cap the briefing under 40 lines and it is at the cap.
        $"The other task verbs are allowed too (start, flag, order, move, assign, add, rename, describe, and a subtask by add --parent); {shim} task prints them. "
            + "Only when the user says so: task start <id> --anyway starts a task now, past the usage pace and holds; task hold <id> stops a task's session and holds it until start --anyway or the user's own comment on it (your relay waits). "
            // Deskbar task 861bbb5a: the lasting twin of --anyway, the page's "Priority" checkbox. Same rule: the user's word only.
            + "Also only when the user says so: task priority <id> on makes it a priority task, whose session keeps starting and waking past the queue, the busy machine and the reserve up to 95% (off clears it). "
            // Task baf83d68, Petre's pick "a" on 2026-12-01: a hold records its reason, so one meant for the limits lifts
            // by itself ("make it better" sat held ten hours on 2026-11-30 with nothing saying why).
            + "When the user's reason is the usage limits, hold with task hold <id> --until-limits, which lifts by itself once they are back; "
            + "a plain hold stays until the user lifts it, so use it only when the user wants the task to wait for them. "
            // Deskbar-reports #32: End and End all sessions' twin. It ends Claude processes and marks the sessions ended by
            // the user, so nothing wakes them again; only the user's word, never a tidy-up of the manager's own. Joined onto
            // this line, under the 40 line cap.
            + $"Only when the user asks for it{(project is null ? "" : ", or for a scheduled run that did not start (below)")}: task end-sessions <id> [<session>] ends a task's sessions and their Claude processes, and nothing wakes them again until the user opens one.",
        // Task 56b76f4a: "when asked to do the work, manager session should create a new task for it". "You do not do the
        // tasks" (the first line) told the manager what not to do, never what to do instead, so asked-for work stalled:
        // on 2026-11-25 the user's "manager doesn't have to tell me each merge" went into the manager's memory folder,
        // and only "don't you need to pr?" got it a task (6a87df67); the voice task (0f73cd0f) came only after the user
        // spelt out "create a task and deploy a claude agent". So asked-for work becomes a task with a session on it at
        // once, unless an open task already covers it. "Memory", not "note": the shim's help calls `task add` adding a
        // note, so "never keep it in a note" would forbid the very verb prescribed here. `task start` without --folder
        // starts where exactly one folder is known (ClaudeStart.Folders: the workspace's other sessions and open VS Code
        // folders), names them when there are several, and refuses when there is none; the manager edits no files and is told to start work rather than dig for it,
        // so the fallback is another task's folder from task show, else asking the user. The new task's title and short
        // id reach the user through the last line ("Name a task by its title and short id"). Kept to five lines because
        // the tests cap the briefing under 40.
        "When the user asks for work (a fix, a change, a feature, an investigation), it becomes a task: never do it, save",
        "  it to your memory or say it is not your job. Asks about how you behave count too: this briefing is Deskbar's code. "
            + "A question you can answer from the board, the usage figures or a transcript is not work: answer it yourself.",
        $"  If an open task covers it, comment there, quoting the user. Otherwise: {shim} task add - --workspace <name> (a few",
        "  words naming the work), task describe <id> - quoting the user, then task start <id>. If start names several folders,",
        "  pass the right one with --folder; if it knows none, use another task's folder on that workspace (task show), else ask.",
        // Task 1e8c8b98: a question the manager asks stops it until the user answers on its page. The commonest refused command was the shim through a variable (D=<shim>; $D task ...),
        // which no allow rule matches, so it is named here. Joined onto the stdin line, under the 40 line cap.
        // Task 01e576f8: the manager runs in auto mode where its page can show a question, so a command off the list is
        // judged by auto mode's checker, not asked; only repeated blocks turn into a question on the page. Where the page
        // cannot show one it runs in dontAsk and such a command is refused. The wording covers both, since the briefing
        // is written without knowing the mode.
        // Task fd1fad6c (the user: "give yourself permission for moving tasks"): ONE SHIM COMMAND PER CALL, NOTHING AFTER IT.
        // On 2026-12-07 the manager ran `<shim> task move c200edf4 Deskbar; <shim> task show c200edf4 | grep -E ...` to
        // move a task and check where it landed, and auto mode's checker blocked it as "Destructive or Unwanted Actions";
        // the user then ran the bare move with `!` and it worked. The move was never missing a permission: the task rule
        // in StartArguments covers it. What its transcript shows is that every lone shim call that day was let through
        // in under a second (the rule), while both calls piped into grep took 1.8 and 2.3 seconds, the checker's time,
        // and one of them was refused. A probe on Claude Code 2.1.337 and 2.1.339 in dontAsk let every one of those forms
        // through, and a --bg auto probe on 2.1.339 decided the piped form in 8 ms, so the rule matches them in a probe;
        // which part sent the manager's call to the checker was not reproduced. So the briefing takes the
        // whole class away: one shim command per call, its reply read whole (it is short JSON), never chained or piped.
        "Free text always goes on stdin with - in its place, never quoted on the command line. Anything off the Allowed list and the reads below may be blocked "
            + "(or wait for the user's yes on your page), so run only what the user's request needs, and the shim always as written: never through a variable, loop or $( ). "
            + "One shim command per call, nothing chained or piped after it (no ;, && or | grep): its reply is short, read it whole; a chained or piped call goes to auto mode's checker, which blocked a task move. "
            + "If a block or refusal stops something the user asked for, tell them in one line what was blocked and why; never rephrase the command to get past it.",
        // Task a2e7022d: a Done task's close is allowed, only on the user's word (the shim cannot tell who asked). Same two
        // lines as the refusal they replace, under the 40 line cap.
        $"Only when the user tells you to: {shim} task close <id> closes a task that is Done (one call per task). Not one still at work, nor a recurring one.",
        $"Refused: delete, close --anyway or --stop-claude, and setting a task to done or closed. The shim answers: {Refusal}",
        // Two pairs of lines joined into one each (task c28ed674), to make room for the report lines under the 40 line cap.
        $"Editing or settling a comment is refused too: {CommentRefusal} When that happens, tell the user and leave the task alone.",
        $"When you quote the user in a comment, start it with the exact marker \"{QuoteMarker}\" and copy their words unchanged. Never paraphrase into a quote.",
        // Task c28ed674, "let the manager session submit a bug report to deskbar": a problem with Deskbar itself goes to
        // Deskbar's developers through `report` (RemoteControl.Report.cs), the twin of Report a problem…, which the user
        // may not be at the screen to fill in. Only when asked, because the report carries a debug dump that lists every
        // window title on the user's screens. The window it opens shows the reference, so the manager does not wait on it.
        $"When the user asks you to report a problem with Deskbar itself to its developers: {shim} report - with what happened",
        // Deskbar task 3b07b250 ("give all briefings invitation to report problems to deskbar automatically, which will be
        // filed and fixed"): what the manager finds wrong in Deskbar ON ITS OWN goes too, unasked, through the --session
        // form, which sends no debug dump and opens no window (RemoteControl.ReportBySession). The dump is why the asked
        // form above stays the user's call; this one carries only the text. Its session id is in its SessionStart line
        // (SessionBriefing.Manager). The `report:*` allow rule already covers it. Joined onto this line, under the 40 line cap.
        "  on stdin, in the user's words, then what you saw. It sends at once with a debug dump; a window on their screen shows the result. "
            + $"A Deskbar bug or inconsistency you find yourself: report it unasked, once, with {shim} report - --session <your session id>, the text on stdin "
            + "and none of the user's data; it sends no dump and no window, and gets filed and fixed.",
        // Task fcdf47f1: the two lines below were one pair before, joined to make room for the "current task" line under
        // the 40 line cap. The user's message carries OpenTaskLine when a task's page was open in the Inbox.
        // Task a30c951a (the user: "i want you to be able to read those figures and pretty much anything else as well ...
        // but this session should never do the work, not because it can't, but because it shouldn't"): the manager reads
        // any file and the shim's read verbs without asking (StartArguments, ReadRules), and "transcript reading" left the
        // never-use list. What keeps it off the work is the sentence here, as the user wanted, not a missing tool. A whole
        // transcript runs to megabytes on a model whose context compacts at 100K, so it greps first and reads a slice. The
        // verbs named are the useful ones, not all of ReadVerbs, to keep the line short. Joined onto the line that was
        // here, under the 40 line cap.
        "Do not take a task of your own: never join one. Never use Monitor, loop, scheduled wakeups or subagents. "
            + $"Reading runs without asking: Read, Grep and Glob on any file (a session's transcript under {ProjectsDir}, the trace log {TraceLog}, a repo's code), "
            + $"and {shim} usage (the five-hour window, the week and the pace, with why), {shim} usage log [--since 2h] [--task <id>], {shim} task costs --window (what each session spent in this five-hour window; --since 13:18 from a time), {shim} usage-alarm, {shim} machine-busy status, {shim} workspaces, {shim} windows. "
            + "Read to answer the user and to see how tasks bear on each other, never to do a task's work: what needs fixing or a deeper look becomes a task, or a comment on its task. "
            + "Grep a transcript before you Read it, then Read only the lines you need (offset and limit).",
        // Task d6317e51: a pasted picture reaches the manager as an image line with a full path (ManagerActions.Send). A
        // task made from that message gets the line on a line of its own in its description, so the task's session can
        // Read the screenshot too. The panel shows such a full-path line as text, not a thumbnail, until a full path is
        // mapped back to the stored relative form.
        "A line ![image](<path>) is a picture the user pasted: Read it. A task made from it gets that line, on its own line, in its description.",
        $"\"Current task\", \"this task\", \"the open task\" mean the one named after \"{OpenTaskOpening}\"; with no such line none was open: ask which.",
        // Task eeb9a59f: the manager has SendMessage again (StartArguments). Comments stay the road to a task's session,
        // because the user reads them on the task; SendMessage is for a session that is not a task, the user's Claude Duet
        // chat above all, which the user asked the assistant to reach.
        // THE SINGLE LINE TO DUET (Deskbar task 1b38d16d, the user: "I want the assistant session to be the one that
        // messages my Duet main channel when something needs me; task sessions report to the assistant, and the assistant
        // decides what to pass on to Duet"). Task sessions are told never to write to Duet (SessionBriefing, the colleague
        // line); they report the way they always have, task ask and comments, and a project assistant already wakes on a
        // new question, a hand-back and a stall (AssistantWakes), so no new road is needed: the wake is the report, and
        // this line says what to pass on. One message per wake keeps Duet as batched as the wakes (MinGap). The Duet
        // message is not the reply: the reply's rules below (no merge reminders, task 6a87df67) are about repeating the
        // bar on the assistant's own page, which the user reads at the desk; Duet is where they read away from it.
        // THE ADDRESS IS THE USER'S SETTING, never something the assistant looks up (Deskbar-reports #174 and #175; DuetChat
        // says why): ListAgents does not list the Duet chat, and an assistant told to find it there picked a task session
        // with Duet in its title. The address itself is NOT written here: this text is fixed when the session starts, and an
        // address changed or removed later would go on being used. The project wake names the current one (AssistantWakes),
        // and `duet-chat status` answers it for any other turn. SendMessage's own text forbids ids that come from other
        // agents, so the line says whose this one is; its answer never confirms delivery, hence "do not send it twice".
        // Joined onto the wake line, under the 40 line cap.
        "You act when the user messages you, or when a message starts with \"Deskbar wake.\" (event wakes, ManagerWakes). "
            + "To reach a task's session, comment on its task. You alone write to the user's Claude Duet chat, their main channel: "
            + "task sessions never do, they report through their tasks and your wakes bring it. "
            + $"SendMessage only to the session_ id the user saved for it in Deskbar's settings: the one this turn's wake names, else what {shim} duet-chat status prints; \"off\" means send nothing. "
            + "ListAgents does not list that chat: a session listed with Duet in its title is not it, never send there. "
            + "On a wake, send Duet only what needs the user now (a question, a merge, a deploy, a stuck task), "
            + "one message per wake with each task's title, short id and the question's own links, never progress or what needs nobody. "
            + "The answer says delivery is not confirmed: that is normal, do not send it twice. That message is not your reply, whose rules follow.",
        .. project is null ? ManagerWakeLines(shim) : AssistantWakeLines(shim),
        // Task 6a87df67: the user, on the manager listing every merge and question after each wake: "manager doesn't have
        // to tell me each merge and needs you now", "tasks do it themselves already on the bar". Every task already shows
        // its own question, pull request and status line on the bar and in the tasks panel, so a manager that lists them
        // again only adds a second copy to read. It reports what no single task can show: how tasks bear on each other.
        "The bar already shows every task's question, pull request to merge and status line. Never repeat them in your reply:",
        // Deskbar task daf85d2a (the user, after the iam.ge assistant printed a gh pr merge loop in its reply: "always
        // generate it inside the task so i can run it here", "make it a deskbar task that when asked for merge commands, it
        // always generates inside the task so i can run it"). Nothing the model writes on the manager's page runs
        // (its transcript gets no runner; since Deskbar task e9aff00f only Deskbar's own merge loop card there has Run here,
        // posted by the project line's Merge loop button with no model turn), while a ```bash block in a task's question gets Run and
        // Run here (MarkdownBlocks.RunButtons). So the loop goes in a task's question, never in the reply: one task per
        // workspace holds it, titled as the one the manager made that day ("iam.ge PRs: merge loop", 3b34a7d4) and as the
        // earlier "iam.ge PRs" (4878e080) the user ran loops from, and asking again refreshes that task rather than making
        // a second. One per PROJECT, not workspace (review): the project line's Merge commands and the shim's
        // `project merge-commands <name>` (InboxProjects.MergeCommands) count per project, and the description names that
        // verb so the session starts from the same list the button shows. Its session writes the loop and asks with it; SessionBriefing's ask line
        // names the merge loop as a command only the user runs. Joined onto this line, under the 40 line cap.
        "  no list of what waits on the user unless they ask for one, no merge reminders, no \"needs you now\". "
            + "When they ask for merge commands (a merge loop), never write them in your reply, where nothing runs them: they go in a task's question, whose command block has a Run button. "
            + $"If an open task titled \"{project ?? "<project>"} PRs: merge loop\" exists, comment there, quoting the user; "
            + $"otherwise task add one with that title, describe it quoting the user and naming {shim} project merge-commands {project ?? "<project>"} (it prints the commands), and start it. "
            + (project is null ? "The project is the one the user names, else the open task's; if neither, ask. " : "")
            + "Its session writes the loop and asks with it. Nobody but the user merges.",
        "Report only what the bar cannot show: sessions that collide or do the same work, work stuck on another task or person,",
        "  one decision that blocks several tasks, a session that stopped twice. If there is none, say so in one line.",
        // Task 2c5de076: the user asked that the manager's answer ask for their attention in the Inbox. Deskbar does that
        // itself when the turn ends (ManagerQuestion.AfterStop), showing the reply's first line; the manager only needs
        // to know the line exists, so that its first line carries the answer. Kept to the one line it replaced: the tests
        // cap the briefing under 40 and it is at the cap.
        "Answer in full only when the user asks you directly. Your reply's first line shows in their Inbox: make it the answer.",
        "Name a task by its title and short id, so the user can find it."]);

    /// <summary>
    /// What a click does, in this order. The stored manager not listed (or nothing stored) while a background session
    /// runs in the manager folder: claim that one (the busy one first, else the newest). Otherwise: nothing stored,
    /// start. Stored today and listed, attach. Stored today, not listed, with its transcript on disk, resume. Stored
    /// today, transcript gone, start. Stored earlier and listed busy, attach (never stop work in progress). Stored earlier,
    /// started with today's flags (<paramref name="startFlags"/>) and its job still listed, running or not: reuse the job
    /// (stop it first when it runs, then /clear; task b0a3537d). Stored earlier otherwise: start, stopping the old one first
    /// when it runs.
    /// </summary>
    /// <param name="startFlags">
    /// ManagerSession.StartFlags as this Deskbar would start the manager now. None (the default, and every caller from
    /// before task b0a3537d) never reuses, so a new day starts a new manager as it did.
    /// </param>
    /// <param name="inManagerFolder">
    /// Whether a listed session's folder is the manager folder (IsManager). The folder is the manager's identity (design,
    /// "Who counts as the manager"), so a manager whose id was never stored is still found by it.
    /// </param>
    public static ManagerStep Next(Maybe<ManagerRecord> stored, DateOnly today, IReadOnlyCollection<ClaudeAgent> listed,
        Func<string, bool> transcriptExists, Func<ClaudeAgent, bool> inManagerFolder, string? startFlags = null)
    {
        // Only rows a process runs (task 7e59e27c): Claude Code goes on listing an ended background session with no pid,
        // and attaching a window to that row makes `claude attach` wake the session itself, beside any wake of Deskbar's.
        // Such a manager counts as not listed, so it is resumed (today's, transcript on disk) or replaced.
        var agent = stored.Bind(record => listed.TryFirst(a => a.SessionId == record.SessionId && a.HasProcess));

        // A NEW DAY'S JOB RUNNING UNDER A CONVERSATION THE RECORD DOES NOT KNOW (review of task b0a3537d): a /clear typed in
        // the manager's terminal or sent from the phone gave the job a new conversation, so `agent` finds nothing, and the
        // Claim below would carry yesterday's conversation into today with no clear. The job is reused instead, unless it
        // is busy: then it is claimed and attached, as a busy job of yesterday's always is (never stop work in progress).
        if (agent.HasNoValue && stored.HasValue && stored.Value.Day != today
            && Reusable(stored.Value, listed, inManagerFolder, startFlags) is { HasValue: true } moved
            && moved.Value.HasProcess && !moved.Value.Busy)
            return new ManagerStep.Reuse(stored.Value.JobId, moved.Value.SessionId, moved, stored.Value.StartedWith!);
        // Task review, Important: a start whose session Claude Code did not list within the search stored nothing, yet
        // runs on. Starting again would put a second Fable manager beside it that nothing ever stops (the keeper leaves
        // the manager folder alone), so a manager found in the folder is today's. Only background sessions: the trust
        // terminal of the first start runs an interactive `claude` there, and no window can be attached to it.
        if (agent.HasNoValue
            && listed.Where(a => a.Background && a.HasProcess && inManagerFolder(a))
                .OrderByDescending(a => a.Busy)
                .ThenByDescending(a => a.StartedAt.GetValueOrDefault(DateTimeOffset.MinValue))
                .TryFirst() is { HasValue: true } found)
            return new ManagerStep.Claim(found.Value);

        if (stored.HasNoValue) return new ManagerStep.StartNew(Maybe<ClaudeAgent>.None);

        var record = stored.Value;

        return record.Day == today
            ? agent.HasValue ? new ManagerStep.Attach(agent.Value)
                : transcriptExists(record.SessionId) ? new ManagerStep.Resume(record.SessionId)
                : new ManagerStep.StartNew(Maybe<ClaudeAgent>.None)
            : agent.HasValue && agent.Value.Busy ? new ManagerStep.Attach(agent.Value)
            : Reusable(record, listed, inManagerFolder, startFlags) is { HasValue: true } job
                ? new ManagerStep.Reuse(record.JobId, job.Value.SessionId, job.Value.HasProcess ? job : Maybe<ClaudeAgent>.None, record.StartedWith!)
            : new ManagerStep.StartNew(agent);
    }

    /// <summary>
    /// The listed row of the record's job when a new day may reuse it (task b0a3537d): the record was started with the
    /// flags this Deskbar would use (<paramref name="startFlags"/>), and Claude Code still lists the job, with a process or
    /// without (an ended background session stays listed). A job no longer listed was removed (`claude rm`), and a resume
    /// by its id would then reopen its FIRST conversation, not the last one, so it is not reused.
    /// </summary>
    // The row is found by the job's short id ("id" in the list), never the conversation id: after a /clear typed in the
    // manager's own terminal the list shows a conversation the record never heard of, and the job is still the same.
    public static Maybe<ClaudeAgent> Reusable(ManagerRecord record, IReadOnlyCollection<ClaudeAgent> listed,
        Func<ClaudeAgent, bool> inManagerFolder, string? startFlags) =>
        startFlags is not null && record.StartedWith == startFlags
            // The running row first, should the list ever show an ended row of the job beside it: reusing the ended one
            // would stop nothing, and the /clear's resume would then fork the running job.
            ? listed.Where(a => a.Background && inManagerFolder(a) && a.ShortId.GetValueOrDefault("") == record.JobShortId)
                .OrderByDescending(a => a.HasProcess)
                .TryFirst()
            : Maybe<ClaudeAgent>.None;

    /// <summary>
    /// The road a message (a page message or an event wake) takes to the manager's one session: the comment roads
    /// (CommentWake.PlanFor), except that a manager listed with a process and no transcript on disk yet is starting, and
    /// the message waits in its inbox for its first turn's end.
    /// </summary>
    // A MANAGER THAT IS STILL STARTING HAS NO TRANSCRIPT YET (Deskbar task 302a3760). Claude Code writes a session's jsonl
    // only once its first turn begins, so for the few seconds between a start (or a new day's /clear, ClearArguments) and
    // that turn the manager runs with no transcript. PlanFor asks for a transcript before anything else, found none, and
    // answered Nothing ("No session of this task can be resumed"), so the message was dropped and Petre got that dialog.
    // Measured twice in the trace: a Manager click started (12:17:43) or cleared (01:56:40) today's manager, a message
    // typed on the page while it was opening waited for the click (Settled), went out a second later (12:17:44, 01:56:49),
    // found the new manager listed with a process and its jsonl not written, and failed; the manager's first prompt
    // arrived a second after that (UserPromptSubmit at 01:56:50). Such a session is not one to stop and resume either: a
    // stop would kill the start's first turn, and a resume without a transcript fails. Its inbox is the road: the turn
    // that is starting ends with a Stop whose waiter finds the message at once (as a busy manager's does), and nothing
    // can claim it first, since every start retires the old waiter (ResumeRetiringWaiter, OrphanedWaiterRetired).
    public static WakePlan Road(TaskSession session, IReadOnlyList<ClaudeAgent> listed, Func<TaskSession, bool> hasTranscript,
        Func<string, bool> waiterLapsed, Func<TaskSession, bool>? toInbox = null) =>
        ClaudeAgents.Runs(listed, session.Id) && !hasTranscript(session)
            ? new WakePlan.Inbox(session.Id)
            : CommentWake.PlanFor([session], listed, hasTranscript, waiterLapsed, toInbox);
}
