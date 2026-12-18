using System.Text;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A NEW TASK IS SORTED INTO THE OPEN ONES BY A CHEAP TRIAGE RUN (Deskbar task d425527d, 2026-12-05). Petre: "when adding
// a task, it should check other tasks and add itself to an existing task if it thinks it could be done with another
// task", then, weighing who should do it: "maybe have a separate, cheaper agent doing the triage? not necessarily a
// manager", "a manager should be able to decide instead of waiting on me", and "that agent report to the manager every
// 30 minutes".
//
// WHAT IT IS. Every new top-level task with no Claude session on it yet gets ONE `claude -p` call (Arguments): Sonnet,
// no tools, no settings, no MCP servers, no transcript, run in the temp folder, given the new task and the open tasks of
// its workspace (Prompt). It answers with one JSON object (Parse): a duplicate of X, a subtask of X, related to X, or
// none. Deskbar applies the answer itself (TaskService.ApplyTriage), leaves a line in both tasks' chats, and the manager
// reads what was done on its next wake (ManagerWakes, "THE THIRD TRIGGER"). Nobody waits on the user.
//
// MEASURED on Petre's machine on 2026-12-05 with exactly these Arguments and a two-task list: it answered in 3.2 seconds
// with {"type":"result","subtype":"success","is_error":false,"result":"{\"verdict\":\"duplicate\",\"task\":\"1a2b3c4d\",
// \"reason\":\"...\"}"} at $0.011, most of it the cache write of Claude Code's own system prompt; a full list of open
// tasks adds a few thousand input tokens to that.
//
// WHY SONNET AND NOT HAIKU. This call closes tasks on its own. A wrong merge buries the user's words inside another
// task's chat, which costs more than a duplicate left open (one session start). The prompt is a few thousand tokens and
// the answer a few dozen, so the better judge costs little; Haiku's guesses at "could be done together" were the worry.
//
// A TASK STARTED AT ONCE IS TRIAGED TOO, AS A SUGGESTION (Deskbar task 09d9e800, 2026-12-13). The first rule was "only
// tasks with no session": a session that starts on a task is told to look through the task list and close its own task
// as a duplicate (`task duplicate-of`), so a second check seemed needless. It was not. A task added and started at once
// on another PC (a hosted start) never got that check: its session's `task list` came back as "the PC that owns the tasks
// is away", because the whole list (every thread in full) was over the link's 1 MB frame, which also cut the link
// (HostedCallRunner, "AN ANSWER TOO BIG FOR THE LINK"). Two running tasks about the same thing were left unmerged, and
// Petre: "make sure triaging works as expected. there are tasks running that should be merged right now", "triage should
// work across computers too". So a task the user made (Wanted when it was added) that is started before its triage runs is still
// triaged, once a session is on it (WantedStarted, ClaudeSessions.Triage): Deskbar runs the call itself, wherever the
// session runs. Its answer is never applied under a running session: it goes to that session as a suggestion
// (TaskService.ApplyTriage), as for a session that joined WHILE the triage ran, and the session decides.
//
// ONLY THE USER'S OWN TASKS (review of this change). A follow-up a session left with `task later`, or a task Deskbar made
// for its own work (the usage investigator), is assigned to Claude from birth and was made on purpose: folding a deferred
// follow-up back into its source would undo the deferral, and closing an investigator's task would strand its start.
//
// IT WAITS FOR THE TASK TO SETTLE (review of this change). The call is not made the instant the task is added: the user
// may be typing its description, and "Add and start Claude" queues its start a moment after the add, so a call made at
// once would judge a bare title and could close the task under a session about to start. The app waits until the task
// has gone untouched for Settle and has no start in flight or queued; ApplyTriage then drops an answer about a task that
// changed while the call ran (its UpdatedAt moved).
//
// A TASK BEING WAITED ON IS LINKED, NOT FOLDED (review of this change). A duplicate's words reach the other task's session
// only while that task is being built (TellTheBuilder's rule): a task waiting on the user's merge would bury them. So
// when the other task has had Claude sessions but is not being built now, a duplicate or a subtask becomes a related link
// and the new task stays open. A task no session has touched yet takes both: its first session reads its links and its
// family at the start.
//
// WHY ONLY THE SAME WORKSPACE. A workspace is in practice one repository, and a task of another repository is never the
// same work. Leaving the others out also keeps the prompt small and the false matches few.
//
// TASKS FINISHED LATELY ARE SHOWN TOO, FOR A LINK ONLY (Deskbar task 64782c01, 2026-12-12). A scan of the board found
// new tasks that repeated work finished days before (a 500 fixed and closed, then reported again as a new task), which
// the triage could not see: it only knew the open tasks. Petre picked "Add finished tasks, last 30 days". So the prompt
// carries a second list, the tasks of the same workspace finished (Done or Closed) in the last FinishedWindow, and the
// triage may answer "related" with one of them. Never more than a link: a duplicate of finished work would close the
// user's new words into a task nobody works on, and a subtask would hang open work under a finished parent. ApplyTriage
// therefore turns any other verdict naming a finished task into "related", and writes no line in the finished task's
// chat (the link shows on its page both ways; a fresh comment would only stir a task the user has put away). Closed
// duplicates are left out: the task they were folded into is the one to link.
//
// UNDOING IT. Every decision is an ordinary link: a duplicate is reopened, a subtask moved out, a related link removed,
// from the task's menu as before. The line in each chat says which.
public static class TaskTriage
{
    /// <summary>How long one triage call may take before it is given up (it decides nothing then).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>The most open tasks put in front of the triage, the most recently changed first.</summary>
    public const int MaxCandidates = 80;

    /// <summary>How far back a finished task is still shown (see "TASKS FINISHED LATELY ARE SHOWN TOO").</summary>
    public static readonly TimeSpan FinishedWindow = TimeSpan.FromDays(30);

    /// <summary>The most finished tasks put in front of the triage, the most recently finished first.</summary>
    public const int MaxFinished = 60;

    /// <summary>
    /// The most characters of the finished tasks' lines in one prompt. The open tasks get the rest of
    /// <see cref="PromptBudget"/>, all of it when nothing was finished lately, so the finished list never crowds them out.
    /// </summary>
    public const int FinishedBudget = 5_000;

    /// <summary>
    /// The most characters of task lines in one prompt. The prompt travels as one command-line argument, and Windows caps
    /// a whole command line at 32,767 characters, so the list stops here whatever MaxCandidates allows.
    /// </summary>
    public const int PromptBudget = 20_000;

    const int TitleLength = 120;
    const int LineLength = 120;
    const int DescriptionLength = 1500;

    /// <summary>
    /// Whether a new task is one the triage looks at: open, top-level (a subtask was put under its parent on purpose),
    /// not recurring, not already a duplicate, with no Claude session on it (a started one goes by WantedStarted), and
    /// the user's own (see "ONLY THE USER'S OWN TASKS").
    /// </summary>
    public static bool Wanted(TaskItem task) =>
        task.IsOpen && task.Status != TaskStatus.Done && task.ParentId.HasNoValue && task.Repeat.HasNoValue
        && task.DuplicateOf.HasNoValue && !task.IsClaudes && task.Assignee.IsMe
        // A task flagged SortingOut has its own short session deciding its workspace and repo; a triage guess would race it.
        && !task.SortingOut;

    /// <summary>
    /// Whether a task the user made, and that was started before its triage ran, is still one to triage now (see "A TASK
    /// STARTED AT ONCE IS TRIAGED TOO"): Wanted without the "no session" and "the user's" parts, since a start makes the
    /// task Claude's. Asked only of a task that was <see cref="Wanted"/> when it was added (the caller remembers that):
    /// a follow-up filed by a session, or a session's own `task new`, is Claude's from birth and never comes here.
    /// </summary>
    public static bool WantedStarted(TaskItem task) =>
        task.IsOpen && task.Status != TaskStatus.Done && task.ParentId.HasNoValue && task.Repeat.HasNoValue
        && task.DuplicateOf.HasNoValue && !task.FiledBySession && !task.SortingOut;

    /// <summary>
    /// How long a started task's triage waits for a session to join it (a start queued for a free slot, or a launch on
    /// another PC). Past it the task goes without a triage: a start that never came has nothing to suggest to.
    /// </summary>
    public static readonly TimeSpan StartedWait = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long a new task must sit untouched before its triage runs (see "IT WAITS FOR THE TASK TO SETTLE"). Each change
    /// to the task (its description typed in, a flag, a start) starts the wait again.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Whether an open task can take a new one: open and not finished (a Done task waits only for the user to close
    /// it), and not a duplicate itself.
    /// </summary>
    public static bool CanTake(TaskItem task) =>
        task.IsOpen && task.Status != TaskStatus.Done && task.DuplicateOf.HasNoValue;

    /// <summary>
    /// The open tasks the new one is compared with: those of its workspace (or, with none, those with none) that can take
    /// it, the most recently changed first, at most <see cref="MaxCandidates"/>.
    /// </summary>
    public static IReadOnlyList<TaskItem> Candidates(TaskBoard board, TaskItem fresh) =>
        board.Tasks
            .Where(t => t.Id != fresh.Id && CanTake(t) && t.WorkspaceId == fresh.WorkspaceId)
            .OrderByDescending(t => t.UpdatedAt)
            .Take(MaxCandidates)
            .ToList();

    /// <summary>
    /// Whether a task is a finished one the triage may link a new task to (see "TASKS FINISHED LATELY ARE SHOWN TOO"):
    /// Done or Closed, and not a closed duplicate (the task it was folded into is the one to link).
    /// </summary>
    public static bool IsFinished(TaskItem task) =>
        (task.Status == TaskStatus.Done || !task.IsOpen) && task.DuplicateOf.HasNoValue;

    /// <summary>
    /// The finished tasks the new one is also shown: those of its workspace (or, with none, those with none) finished
    /// within <see cref="FinishedWindow"/> of <paramref name="now"/> (TaskStats.FinishedAt), the most recently finished
    /// first, at most <see cref="MaxFinished"/>. A recurring task between runs is left out: it is not finished, only
    /// resting, and it takes nothing new either.
    /// </summary>
    public static IReadOnlyList<TaskItem> Finished(TaskBoard board, TaskItem fresh, DateTimeOffset now) =>
        board.Tasks
            .Where(t => t.Id != fresh.Id && IsFinished(t) && !t.IsBetweenRuns && t.WorkspaceId == fresh.WorkspaceId)
            .Select(t => (Task: t, At: TaskStats.FinishedAt(t).Map(f => f.At)))
            .Where(f => f.At.HasValue && now - f.At.Value <= FinishedWindow)
            .OrderByDescending(f => f.At.Value)
            .Take(MaxFinished)
            .Select(f => f.Task)
            .ToList();

    /// <summary>
    /// The prompt: the new task, the open tasks one per line (each with its 8-character id), then the tasks finished
    /// lately the same way, the four answers and the JSON shape to answer in. The finished lines stop at
    /// <see cref="FinishedBudget"/> characters and all lines together at <see cref="PromptBudget"/>.
    /// </summary>
    public static string Prompt(TaskItem fresh, IReadOnlyList<TaskItem> candidates, IReadOnlyList<TaskItem>? finished = null)
    {
        var done = Lines(finished ?? [], FinishedBudget);
        var open = Lines(candidates, PromptBudget - done.Length);
        var description = Description(fresh) is { Length: > 0 } text ? $"\nDescription: {text}" : "";
        var finishedPart = done.Length > 0
            ? "Tasks finished in the last 30 days (only \"related\" may name one of these; the same line shape):\n" + done + "\n\n"
            : "";
        return
            "You sort a new task into a person's task list. Answer with one JSON object and nothing else.\n\n"
            + $"The new task:\nTitle: {Cut(fresh.Title, TitleLength * 4)}{description}\n\n"
            + "The open tasks (id, status, title, then its status line or the start of its description):\n"
            + open + "\n\n"
            + finishedPart
            + "Choose one verdict:\n"
            + "- \"duplicate\": the new task asks for the same thing as one open task, or for a small change to what that "
            + "task is building, so one session doing both is natural.\n"
            + "- \"subtask\": the new task is a separate piece of work that clearly belongs under one open task, as one of "
            + "its steps.\n"
            + "- \"related\": it touches the same feature as one open task but is its own work"
            + (done.Length > 0 ? ", or it repeats, reopens or follows up one finished task" : "") + ".\n"
            + "- \"none\": no task fits. Choose this whenever you are unsure: a wrong merge hides the person's words.\n\n"
            + "Answer exactly in this shape, with the task's 8-character id (empty for none) and one short sentence "
            + "the person will read:\n"
            + "{\"verdict\":\"duplicate|subtask|related|none\",\"task\":\"1a2b3c4d\",\"reason\":\"...\"}";
    }

    // The tasks' lines, one per line, stopping before the line that would pass `budget` characters.
    static string Lines(IReadOnlyList<TaskItem> tasks, int budget) =>
        tasks
            .Select(Line)
            .Aggregate((Text: new StringBuilder(), Full: false), (acc, line) =>
                acc.Full || acc.Text.Length + line.Length > budget
                    ? (acc.Text, true)
                    : (acc.Text.AppendLine(line), false))
            .Text.ToString().TrimEnd();

    /// <summary>
    /// The call's arguments to `claude`, the same lean one-shot as UsageLimitProbe's (see its header for each flag) with
    /// Sonnet and one JSON document as output. <paramref name="sessionId"/> is chosen by the caller so the run can be left
    /// out of the session list while it runs, as the probe is.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string prompt, string sessionId) =>
    [
        "-p", "--model", "sonnet", "--no-session-persistence", "--session-id", sessionId, "--setting-sources", "",
        "--strict-mcp-config", "--tools", "", "--disable-slash-commands", "--output-format", "json", prompt,
    ];

    /// <summary>
    /// Reads the call's output: Claude Code's result document (`--output-format json`), whose `result` is the model's
    /// text, and in it the JSON object asked for. The task it names must be one of <paramref name="candidates"/>, the open
    /// and the finished tasks it was shown together (by a
    /// unique id prefix), or the verdict is a failure: a guess at a task the triage was never shown is never applied.
    /// "none" is a success with no target.
    /// </summary>
    public static Result<TriageVerdict> Parse(string output, IReadOnlyList<TaskItem> candidates) =>
        ResultText(output)
            .Bind(Answer)
            .Bind(answer => answer.Kind == TriageKind.None
                ? Result.Success(new TriageVerdict(TriageKind.None, Maybe<Guid>.None, answer.Reason))
                : Target(answer.Task, candidates).Map(target => new TriageVerdict(answer.Kind, Maybe.From(target), answer.Reason)));

    /// <summary>
    /// What a session on the task reads instead of a change made under it, one that joined while the triage ran or one
    /// whose task was started at once (see "A TASK STARTED AT ONCE IS TRIAGED TOO"): the triage's answer as a suggestion,
    /// with the command that would carry it out.
    /// </summary>
    public static string Suggestion(TaskItem task, TaskItem target, TriageVerdict verdict) =>
        $"Deskbar's triage compared your task with the open and lately finished ones and thinks it is {Phrase(verdict.Kind)} task "
        + $"{target.Id.ToString()[..8]} \"{Cut(target.Title, TitleLength)}\": {Cut(verdict.Reason, 300)} "
        + verdict.Kind switch
        {
            TriageKind.Duplicate => $"If you agree, close yours with {SessionBriefing.Shim} task duplicate-of {target.Id.ToString()[..8]}; "
                + "if not, carry on. No reply is needed.",
            TriageKind.Related => $"If you agree, link them with {SessionBriefing.Shim} task relate {target.Id.ToString()[..8]}. No reply is needed.",
            _ => "Weigh it with your own look through the task list. No reply is needed.",
        };

    /// <summary>The line in the new task's chat for a decision that was applied.</summary>
    public static string NoteOnTask(TriageKind kind, TaskItem target, string reason) =>
        kind switch
        {
            TriageKind.Duplicate => $"Deskbar's triage closed this as a duplicate of \"{Cut(target.Title, TitleLength)}\" "
                + $"({target.Id.ToString()[..8]}): {Cut(reason, 300)} Reopen it if it is work of its own.",
            TriageKind.Subtask => $"Deskbar's triage made this a subtask of \"{Cut(target.Title, TitleLength)}\" "
                + $"({target.Id.ToString()[..8]}): {Cut(reason, 300)} Move it out from its menu if it is work of its own.",
            _ => $"Deskbar's triage linked this as related to {(CanTake(target) ? "" : "the finished task ")}\"{Cut(target.Title, TitleLength)}\" "
                + $"({target.Id.ToString()[..8]}): {Cut(reason, 300)}",
        };

    /// <summary>
    /// The line in the other task's chat for a decision that was applied (an open task only: TaskService.ApplyTriage
    /// writes none into a finished one, see "TASKS FINISHED LATELY ARE SHOWN TOO").
    /// </summary>
    public static string NoteOnTarget(TriageKind kind, TaskItem task, string reason) =>
        kind switch
        {
            TriageKind.Duplicate => $"Deskbar's triage folded the new task \"{Cut(task.Title, TitleLength)}\" "
                + $"({task.Id.ToString()[..8]}) into this one: {Cut(reason, 300)}",
            TriageKind.Subtask => $"Deskbar's triage put the new task \"{Cut(task.Title, TitleLength)}\" "
                + $"({task.Id.ToString()[..8]}) under this one as a subtask: {Cut(reason, 300)}",
            _ => $"Deskbar's triage linked the new task \"{Cut(task.Title, TitleLength)}\" "
                + $"({task.Id.ToString()[..8]}) as related: {Cut(reason, 300)}",
        };

    /// <summary>
    /// What the session building a task reads when the triage put a new task under it as a subtask: a parent cannot be
    /// marked done while a subtask is unfinished (SubtaskWait), so the session must know it has one.
    /// </summary>
    // Under a batch (TaskItem.Batch, Deskbar task efab8102) the subtask gets no session of its own, so the batch's session
    // is told to build it into its own work, and that its Done finishes the subtask too.
    public static string SubtaskAdded(TaskItem task, string reason, bool batch = false) =>
        $"Deskbar's triage put the new task {task.Id.ToString()[..8]} \"{Cut(task.Title, TitleLength)}\" under yours as a subtask: "
        + $"{Cut(reason, 300)} Read it ({SessionBriefing.Shim} task show {task.Id.ToString()[..8]}). "
        // A repeating task put under yours never finishes, so it never holds your Done (SubtaskWait's header, task
        // 10ba2fd2); saying otherwise had a session believe its task could never be done (Deskbar task e6162fff, #134).
        + (task.Repeat.HasValue
            ? "It repeats on its own schedule, so it never holds your task's done: mark your task done once your own work is. No reply is needed."
            : batch
            ? "Your task is a batch, so no session starts on it: build it into your own work and pull request, and your task done finishes it too; "
              + "if it does not belong in the batch, say so in its thread so the user can move it out. No reply is needed."
            : "Your task cannot be marked done while it is unfinished: do it with your work, or start a session on it, or if it does not belong under yours, "
              + "say so in its thread so the user can move it out. No reply is needed.");

    /// <summary>How the manager's wake names a decision (ManagerWakes).</summary>
    public static string Phrase(TriageKind kind) =>
        kind switch
        {
            TriageKind.Duplicate => "a duplicate of",
            TriageKind.Subtask => "a subtask of",
            TriageKind.Related => "related to",
            _ => "unlike",
        };

    // One task's line in the prompt: id, status, title, then its status line, or failing that the start of its description.
    static string Line(TaskItem task)
    {
        // Pickup's own lines say why a task waits, not what it is about (Deskbar task 33dbf200): the description goes instead.
        var detail = task.StatusLine.Trim() is { Length: > 0 } status && !TaskPickup.IsPickupLine(status) ? status : Description(task);
        var tail = detail.Length > 0 ? $": {Cut(detail, LineLength)}" : "";
        return $"- {task.Id.ToString()[..8]} [{Status(task.Status)}] \"{Cut(task.Title, TitleLength)}\"{tail}";
    }

    static string Status(TaskStatus status) =>
        status switch
        {
            TaskStatus.Backlog => "not started",
            TaskStatus.InProgress => "in progress",
            TaskStatus.WaitingOnYou => "waiting on the person",
            TaskStatus.WaitingOnOthers => "waiting on others",
            _ => status.ToString().ToLowerInvariant(),
        };

    // The description's text without its pictures' markdown (TaskImages) and its voice notes' recording lines (TaskAudio:
    // the model cannot hear them, and the words are in the text already), cut to DescriptionLength.
    static string Description(TaskItem task) => Cut(TaskImages.Split(TaskAudio.Strip(task.Description)).Text, DescriptionLength);

    // Claude Code's result document: its `result` string when the run succeeded, a failure naming what it was otherwise.
    internal static Result<string> ResultText(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Result.Failure<string>("the output is not a JSON object");
            if (root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True)
                return Result.Failure<string>($"claude reported an error: {Cut(Text(root, "result") ?? "", 200)}");
            return Text(root, "result") is { } result
                ? Result.Success(result)
                : Result.Failure<string>("the output has no result");
        }
        catch (JsonException e)
        {
            return Result.Failure<string>($"the output is not JSON: {e.Message}");
        }
    }

    // The JSON object inside the model's text (it may wrap it in a code fence or a sentence despite being told not to).
    static Result<(TriageKind Kind, string Task, string Reason)> Answer(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return Result.Failure<(TriageKind, string, string)>($"no JSON object in the answer: {Cut(text, 200)}");
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            var kind = (Text(root, "verdict") ?? "").Trim().ToLowerInvariant() switch
            {
                "duplicate" => Maybe.From(TriageKind.Duplicate),
                "subtask" => Maybe.From(TriageKind.Subtask),
                "related" => Maybe.From(TriageKind.Related),
                "none" => Maybe.From(TriageKind.None),
                _ => Maybe<TriageKind>.None,
            };
            return kind.ToResult($"an unknown verdict in the answer: {Cut(text, 200)}")
                .Map(k => (k, (Text(root, "task") ?? "").Trim(), (Text(root, "reason") ?? "").Trim()));
        }
        catch (JsonException e)
        {
            return Result.Failure<(TriageKind, string, string)>($"the answer's JSON does not read: {e.Message}");
        }
    }

    // The candidate the answer names, by a unique prefix of its id of at least 6 characters.
    static Result<Guid> Target(string id, IReadOnlyList<TaskItem> candidates)
    {
        var key = id.Trim().ToLowerInvariant();
        if (key.Length < 6) return Result.Failure<Guid>($"the answer names no task id: \"{key}\"");
        var matches = candidates.Where(t => t.Id.ToString().StartsWith(key, StringComparison.Ordinal)).Take(2).ToList();
        return matches.Count == 1
            ? Result.Success(matches[0].Id)
            : Result.Failure<Guid>($"the answer's task \"{key}\" is {(matches.Count == 0 ? "none of the tasks it was shown" : "not unique")}");
    }

    static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static string Cut(string text, int limit) =>
        text.ReplaceLineEndings(" ").Trim() is var line && line.Length > limit ? line[..(limit - 1)].TrimEnd() + "…" : line;
}

/// <summary>The four answers a triage can give (TaskTriage).</summary>
public enum TriageKind { None, Duplicate, Subtask, Related }

/// <summary>A triage's answer for one new task: what it is to the open task it names, and why, for the user to read.</summary>
public sealed record TriageVerdict(TriageKind Kind, Maybe<Guid> Target, string Reason);

/// <summary>
/// What Deskbar did with a triage's answer (TaskService.ApplyTriage), kept in memory for the manager's next wake
/// (ManagerWakes). <paramref name="Applied"/> false: a session had joined the task meanwhile, so the answer went to it as
/// a suggestion and nothing was changed.
/// </summary>
public sealed record TriageDecision(Guid TaskId, TriageKind Kind, Guid Target, string Reason, bool Applied, DateTimeOffset At);
