using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// The tasks panel's search box, decided here so the panel only draws it (spec
// docs/superpowers/specs/2026-11-23-tasks-panel-design.md). Case-insensitive, and every typed word must match, in the
// title, or with the "Text" tick on (InText) anywhere in the title, the status line, the question, the description or a
// comment: "store tier" then finds "Store submission" asking "Which price tier?" (see "Titles only by default" and "The
// words are looked for in the text too" below).
//
// TITLES ONLY BY DEFAULT (Deskbar task b1db5946, Petre: "have a tick near search to include text, search in titles only
// by default"). Searching every text of every task made a short word like "deskbar pr" match most of the board, because
// status lines, comments and descriptions name pull requests and the app all the time. So the words are looked for in
// the title alone, and the "Text" tick beside the box (TasksPanelState.SearchInText, kept across restarts) widens them
// to the status line, the question, the description and the comments as before. Only the words change: an id or a pull
// request is a lookup either way (below), since those are not words of a text.
// Not persisted: a fresh open starts with None, like every other filter. A value record, so the panel's redraw
// signature can compare two searches by their text.
//
// SEARCH BY ID (task 6e4dc116, Petre: "searching for tasks by their id, like 173ef268 should give me that task, from all
// sections, including closed"). A task's id is what every Claude session, comment and status line names it by (the
// first eight characters, "173ef268"), so typing it is how he finds the task one of those talks about. Text that reads
// as the start of an id (IdPrefix: hex digits, dashes and braces allowed, at least MinIdDigits of them) matches every
// task whose id starts with it, and Found hands the panel those tasks as a LOOKUP: shown in whatever section they are
// in, closed and snoozed included, past every other filter (status, workspace, goal, assignee, Claude working). A
// filter that hid the very task asked for by id would make the box look broken. When no task's id starts with the text
// it is an ordinary word search again, so "decade" or "beef" still find titles.
//
// SEARCH BY PULL REQUEST (task e7aa49b1, Petre: "add it to the task so that i can search by pr id in tasks"). Text that
// names a pull request ("523", "#523", "PR 523", "Deskbar #523" or its URL; TaskPullRequests.Query) finds every task that
// has it (TaskPullRequests.Of: the ones its sessions opened, and the ones its texts link) the same way an id does: as a
// lookup, in every section and past every filter. Digits can be both an id prefix and a pull request number ("1234"),
// and then Found holds the tasks of either. When no task has it, it is an ordinary word search again.
//
// A LOOKUP KEEPS THE WORD MATCHES (task 0870c5d3, Petre searched "85" and got one task: "are there no more tasks that have
// 85 in the name?"). "85" read as pull request 85, one closed task linked a #85 in another repository, so Found turned the
// search into a lookup of that one task and the word search was dropped: "Past 85% running sessions ..." and the rest
// never showed. A lookup now also holds every task the words admit, so a number finds the task with that pull request
// or id AND every task that says it. Only the id and pull request hits go past the panel's filters; the word matches stay
// under them (Found's `shown`), as in any word search. Taken from the whole board they swamped the list: typing "85"
// passes through "8", pull request 8 on the real board, and every closed task with an 8 anywhere in its thread came up
// (review of this change, 394 of 772 tasks). Text that names no pull request and starts no task's id is still the
// ordinary word search under the panel's filters.
//
// THE WORDS ARE LOOKED FOR IN THE TEXT TOO (same task: "or even in the text?"): the description and every comment, besides
// the title, the status line and the question. The image lines of the description and comments are left out first
// (TaskImages.Split), because their paths carry the task id and a timestamp, so "85" or "2026" would match every task
// with a picture. A cheap Contains on the raw text comes first, and the image lines are only taken out when it hits, so
// a search does not run a regex over every comment of every task on each redraw.
public sealed record TaskSearch(string Text, bool InText = false)
{
    public static readonly TaskSearch None = new("");

    // The fewest hex digits read as an id. Four keeps a short hex word ("add", "bad") a word, and a four-digit prefix is
    // already shared by only one task in 65536, so it is unambiguous on any real board. Petre types the eight-digit form.
    const int MinIdDigits = 4;

    // The typed words, split on any whitespace; empty entries dropped, so "  a   b " is two words. Computed, not a
    // field: a record's equality compares its fields, and an array field would compare by reference, so two searches
    // with the same text would no longer be equal.
    string[] words => Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Nothing typed (or only spaces): the search admits every task.</summary>
    public bool IsBlank => words.Length == 0;

    /// <summary>
    /// Whether every typed word occurs, ignoring case, in the task's title, or with <see cref="InText"/> in its title,
    /// status line, question, description or one of its comments (each word may be in a different one), or the text is the start of the task's id or names one of
    /// its pull requests (see "Search by id" and "The words are looked for in the text too" above).
    /// </summary>
    public bool Admits(TaskItem task) =>
        MatchesId(task)
        || MatchesPullRequest(task)
        || MatchesWords(task);

    // Every typed word in the title, or with InText in one of the task's texts (see "Titles only by default" above). The
    // short fields are plain text; the description and the comments may hold image lines, which are matched without them
    // (Says). No words at all is a match: a blank search admits every task (IsBlank), as All over nothing is true.
    bool MatchesWords(TaskItem task) =>
        words.All(word =>
            task.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
            || (InText && InTexts(task, word)));

    // The word in the status line, the question, the description or a comment: what the "Text" tick adds to the title.
    static bool InTexts(TaskItem task, string word) =>
        new[] { task.StatusLine, task.Question.GetValueOrDefault("") }.Any(field => field.Contains(word, StringComparison.OrdinalIgnoreCase))
        || new[] { task.Description }.Concat(task.Comments.Select(c => c.Markdown)).Any(markdown => Says(markdown, word));

    // Whether a markdown text holds the word outside its image lines and its voice notes' recording lines (TaskAudio:
    // "Recording" and a file name are not what anyone typed). The raw Contains decides a miss without the regex; only a
    // hit is checked again on the text with those lines taken out (see the header).
    static bool Says(string markdown, string word) =>
        markdown.Contains(word, StringComparison.OrdinalIgnoreCase)
        && TaskImages.Split(TaskAudio.Strip(markdown)).Text.Contains(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>The board with only the tasks this search admits; a blank search returns the same board.</summary>
    public TaskBoard Narrow(TaskBoard board) =>
        IsBlank ? board : new TaskBoard(board.Tasks.Where(Admits).ToArray());

    /// <summary>
    /// The text as the start of a task id, in the 32-digit form with no dashes and in lower case: "173ef268",
    /// "6e4dc116-25fd" and "{6E4DC116" all qualify. None when it is anything but hex digits, dashes and braces around
    /// one word, when it has fewer than <see cref="MinIdDigits"/> digits, or more than an id has.
    /// </summary>
    public Maybe<string> IdPrefix
    {
        get
        {
            var digits = Text.Trim().Replace("-", "").Replace("{", "").Replace("}", "").ToLowerInvariant();
            return digits.Length is >= MinIdDigits and <= 32 && digits.All(Uri.IsHexDigit)
                ? Maybe<string>.From(digits)
                : Maybe<string>.None;
        }
    }

    /// <summary>Whether the text is the start of this task's id (see <see cref="IdPrefix"/>).</summary>
    public bool MatchesId(TaskItem task) =>
        IdPrefix.Map(prefix => task.Id.ToString("N").StartsWith(prefix, StringComparison.Ordinal)).GetValueOrDefault(false);

    /// <summary>The pull request the text names, if it names one (see "Search by pull request" above).</summary>
    public Maybe<PullRequestQuery> PullRequest => TaskPullRequests.Query(Text);

    /// <summary>Whether the text names a pull request this task has (see "Search by pull request" above).</summary>
    public bool MatchesPullRequest(TaskItem task) => PullRequest.Map(q => q.Matches(task)).GetValueOrDefault(false);

    /// <summary>
    /// The tasks whose id starts with the text, or that have the pull request it names, as their own board, when there
    /// is at least one: the panel shows them in every section and past every other filter (see "Search by id" and
    /// "Search by pull request" above). None when the text is neither or no task's id or pull request matches, and the
    /// search is then an ordinary word search. This overload adds no word matches; the panel's adds the ones its filters
    /// show (see "A lookup keeps the word matches" above).
    /// </summary>
    public Maybe<TaskBoard> Found(TaskBoard board) => Found(board, _ => false);

    /// <param name="shown">
    /// Whether the panel's other filters (status, workspace, assignee, goal, Claude switch) let a task through. The word
    /// matches come along only when they do: the id and pull request hits are the lookup and go past every filter, the
    /// rest is the ordinary word search and stays under them (see "A lookup keeps the word matches" above).
    /// </param>
    public Maybe<TaskBoard> Found(TaskBoard board, Func<TaskItem, bool> shown)
    {
        if (IdPrefix.HasNoValue && PullRequest.HasNoValue) return Maybe<TaskBoard>.None;
        // Only an id or a pull request makes it a lookup; once it is one, the word matches the filters show come along,
        // in the board's own order.
        var hits = board.Tasks.Where(t => MatchesId(t) || MatchesPullRequest(t)).Select(t => t.Id).ToHashSet();
        return hits.Count > 0
            ? Maybe<TaskBoard>.From(new TaskBoard(board.Tasks.Where(t => hits.Contains(t.Id) || (shown(t) && MatchesWords(t))).ToArray()))
            : Maybe<TaskBoard>.None;
    }
}

/// <summary>
/// The panel's three-way Claude switch (task 10b49554, option B of the mockup), which replaced the "Claude working" chip:
/// off (<see cref="Off"/>), every task with a live session (<see cref="Any"/>, what the chip did), only those with a
/// session working right now (<see cref="Working"/>), or only those whose sessions are all idle (<see cref="Idle"/>).
/// </summary>
// Saved by name (AppState.TasksPanelState.ClaudeFilter), so the order may change; Off stays first, the default.
public enum ClaudeSessionFilter { Off, Any, Working, Idle }

// The panel's Claude switch: only tasks with at least one live session (TaskItem.HasLiveSession), split by `busy`, the
// test of whether one of the task's sessions is working (ClaudeActivity, held through one quiet poll). Off returns the
// same board, as TaskGoalFilter.Narrow does for All.
public static class ClaudeWorking
{
    /// <summary>The "Claude working" chip's narrowing before the switch: on is <see cref="ClaudeSessionFilter.Any"/>.</summary>
    public static TaskBoard Narrow(TaskBoard board, bool on) =>
        Narrow(board, on ? ClaudeSessionFilter.Any : ClaudeSessionFilter.Off, _ => false);

    /// <param name="keep">A task shown whatever the switch says: the selected one, so it does not vanish from under Petre.</param>
    public static TaskBoard Narrow(TaskBoard board, ClaudeSessionFilter filter, Func<TaskItem, bool> busy, Maybe<Guid> keep = default) =>
        filter == ClaudeSessionFilter.Off ? board
        : new TaskBoard(board.Tasks.Where(t => Admits(filter, t, busy) || keep.Map(id => id == t.Id).GetValueOrDefault(false)).ToArray());

    /// <summary>Whether the switch shows the task (every task while it is off).</summary>
    public static bool Admits(ClaudeSessionFilter filter, TaskItem task, Func<TaskItem, bool> busy) => filter switch
    {
        ClaudeSessionFilter.Any => task.HasLiveSession,
        ClaudeSessionFilter.Working => task.HasLiveSession && busy(task),
        ClaudeSessionFilter.Idle => task.HasLiveSession && !busy(task),
        _ => true,
    };
}

// A click on a server's chip (Deskbar task 5602b339, Petre picked the machine-name chip of the mockup
// https://claude.ai/artifact/WaWndkBnxZM7Jq1dBwm4fx and added "when i click on it, filter the tasks running on it"): only
// the tasks with a live session on that server, by its id (TaskSession.Host), never by its machine name, since a server's
// name can change and two servers may share one. The bar's per-server load button (task 12bb31f2) narrows the same way,
// through TasksBoard.ShowOnServer. None returns the same board, as the other filters' Off does.
public static class HostFilter
{
    /// <param name="keep">A task shown whatever the filter says: the selected one, so it does not vanish from under the user.</param>
    public static TaskBoard Narrow(TaskBoard board, Maybe<Machine> machine, Maybe<Guid> keep = default) =>
        machine.HasNoValue ? board
        : new TaskBoard(board.Tasks.Where(t => Admits(machine, t) || keep.Map(id => id == t.Id).GetValueOrDefault(false)).ToArray());

    /// <summary>The same, by a server's id (the chips on lines, the load button of task 12bb31f2).</summary>
    public static TaskBoard Narrow(TaskBoard board, Maybe<Guid> host, Maybe<Guid> keep = default) =>
        Narrow(board, host.Map(Machine.Of), keep);

    /// <summary>Whether the filter shows the task: every task while it is off, else one with a live session on the machine.</summary>
    public static bool Admits(Maybe<Machine> machine, TaskItem task) =>
        machine.Match(m => RunsOn(task, m), () => true);

    /// <summary>The same, by a server's id.</summary>
    public static bool Admits(Maybe<Guid> host, TaskItem task) => Admits(host.Map(Machine.Of), task);

    /// <summary>Whether a live session of the task runs on the server <paramref name="host"/>.</summary>
    public static bool RunsOn(TaskItem task, Guid host) => RunsOn(task, Machine.Of(host));

    /// <summary>
    /// Whether a live session of the task runs on <paramref name="machine"/>: on this PC, a live session with no host; on
    /// a server, one whose host is that server. A task with sessions on both runs on both.
    /// </summary>
    public static bool RunsOn(TaskItem task, Machine machine) =>
        task.Sessions.Any(s => s.IsLive && s.Host == machine.Server);

    /// <summary>
    /// The server the task's newest live hosted session runs on, for the chip on its line; none while every live session of
    /// the task runs on this PC. A task with sessions on two servers shows the newer one's: the line has room for one chip.
    /// </summary>
    public static Maybe<Guid> HostOf(TaskItem task) =>
        task.Sessions.Where(s => s.IsLive && s.Hosted).OrderByDescending(s => s.Joined).Select(s => s.Host).FirstOrDefault();
}

/// <summary>
/// A machine Claude sessions run on (Deskbar task 5602b339): this PC (<see cref="ThisPc"/>, no server) or a paired server
/// by its id (TaskSession.Host). The value the machine chips filter by: the chip on a line names a server, and the
/// "workspace row" chips of the Inbox (Petre picked option B of https://claude.ai/artifact/1XjhT92txtWb32pmSBy4y9) name
/// this PC and every server.
/// </summary>
public readonly record struct Machine(Maybe<Guid> Server)
{
    /// <summary>This PC.</summary>
    public static Machine ThisPc => default;

    /// <summary>A paired server.</summary>
    public static Machine Of(Guid server) => new(server);

    /// <summary>Whether this is this PC rather than a server.</summary>
    public bool IsThisPc => Server.HasNoValue;
}

// The Filter sheet's "Waiting for merge" chip (Deskbar task 4d890f8c): only the tasks whose Inbox mark is
// InboxMark.WaitsForMerge, the ones the Claude tab lists under "Waiting for merge". `waits` is the App's own test of that
// mark (TasksBoard.MarkWaitsForMerge), so the chip, its count and the section never keep two definitions of it. It goes
// by the task's mark wherever its line is drawn: a pinned task, which the Inbox draws under Pinned, is counted and shown.
// Off returns the same board, as ClaudeWorking.Narrow does.
public static class WaitingForMergeOnly
{
    /// <param name="keep">A task shown whatever the chip says: the selected one, so it does not vanish from under the user.</param>
    public static TaskBoard Narrow(TaskBoard board, bool on, Func<TaskItem, bool> waits, Maybe<Guid> keep = default) =>
        !on ? board
        : new TaskBoard(board.Tasks.Where(t => waits(t) || keep.Map(id => id == t.Id).GetValueOrDefault(false)).ToArray());

    /// <summary>Whether the chip shows the task (every task while it is off).</summary>
    public static bool Admits(bool on, TaskItem task, Func<TaskItem, bool> waits) => !on || waits(task);
}
