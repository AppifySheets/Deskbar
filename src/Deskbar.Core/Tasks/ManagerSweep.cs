using System.Text;
using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// A task that names another task's pull request in its own words while the two are not linked: <paramref name="Waiting"/>
/// mentions <paramref name="Link"/>, which is one of <paramref name="Owner"/>'s pull requests.
/// </summary>
public sealed record SharedPullRequest(TaskItem Waiting, TaskItem Owner, PullRequestLink Link);

// THE TIMED SWEEP: A FRESH MANAGER LOOKS OVER THE WHOLE BOARD EVERY FEW HOURS (Deskbar task 636e2394). The user: "i want a
// fresh session take a look at all the tasks every so often. do you think it should be a new overseer session, or a
// manager?"; the manager recommended a fresh manager conversation per sweep rather than a second overseer role, and the
// user agreed ("okay on the overseeer, manager", "file it and build it").
//
// WHY THE SAME JOB, CLEARED, AND NOT A SECOND SESSION. The manager is one background job that a new day already reuses
// with Claude Code's /clear (task b0a3537d, ManagerStep.Reuse): the conversation starts empty, the phone app keeps its
// one entry, and only one manager can ever run. A sweep is that same road on a timer: the job is cleared and its first
// turn is the sweep's message (Message) instead of the plain overview. So the sweep reads the board without the long
// conversation it would otherwise carry, two managers never run side by side, and nothing new shows up on the phone.
//
// WHEN (Due). The clear throws away the manager's conversation, so a sweep waits for a moment when nothing is lost:
//   * only today's manager (the user opened it today, the same opt-in as the event wakes);
//   * at least Every since its conversation began (ManagerRecord.Began; a start, a new day's clear, the page's Clear or the
//     last sweep), so any fresh start resets the clock;
//   * the manager idle, with no question of its own open, no answer the user has not read yet, no dot, and the user not
//     writing to it from its page for UserQuiet: each of those is a conversation the user is in the middle of;
//   * the manager's terminal window closed, since the clear's stop closes it (the page's Compact refuses for the same
//     reason);
//   * the user at the PC within the last Every, so a night or a weekend away does not spend a Fable turn every few hours
//     on a board nobody is reading;
//   * Deskbar's own work not stopped by the usage pace (the event wakes wait the same way).
//
// WHAT (Message). The sweep's message starts with ManagerWakes.Prefix, so the turn counts as a wake and not as the answer
// to the user (ManagerQuestion.AfterPrompt). The briefing is at its 40 line cap, so the message carries its own
// instructions, as the red run and triage sections of a wake do. It folds in task 7a3194cb ("Periodic triage of open
// tasks"), closed as a duplicate of this one: Deskbar finds, without a model, tasks that name another task's pull request
// while the two are not linked (SharedPullRequests), and the manager links them; two tasks that look like one job are
// only suggested to the user, never closed, because merging two tasks that each have a session costs one of them its
// context (that session's reading of the board on 2026-12-15).
//
// A PURE CLASS, like ManagerWakes: the record, the board, the list and the readings come in; ManagerActions.SweepIfDue
// does the clearing.
public static class ManagerSweep
{
    /// <summary>How long a manager conversation lives before a sweep replaces it with a fresh one.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromHours(3);

    /// <summary>How long since the user's last message on the manager's page before a sweep may clear the conversation.</summary>
    public static readonly TimeSpan UserQuiet = TimeSpan.FromHours(1);

    /// <summary>At most this many shared pull requests are listed in one sweep's message, so a busy board stays readable.</summary>
    public const int PairsListed = 10;

    /// <summary>How the sweep's message starts: a wake (ManagerWakes.Prefix), then the word that tells it is the sweep.</summary>
    public const string Opening = ManagerWakes.Prefix + " Sweep.";

    /// <summary>Whether a sweep is due now (see the header's "WHEN").</summary>
    /// <param name="windowOpen">The manager's terminal window is open on the user's screen.</param>
    /// <param name="sinceLastInput">How long since the user last touched the keyboard or mouse.</param>
    /// <param name="held">Deskbar's own work is stopped by the usage pace (ClaudeSessions.StopsAutomaticWork).</param>
    public static bool Due(ManagerRecord record, IReadOnlyCollection<ClaudeAgent> listed, DateOnly today, DateTimeOffset now,
        bool windowOpen, TimeSpan sinceLastInput, bool held) =>
        record.Day == today
        && (record.Began ?? record.Since) is { } began && now - began >= Every
        // Listed with a process and idle: not in a turn, not waiting on a permission question or dialog mid-turn (a stop
        // would kill that turn), and not down. A manager the daemon retired is the keeper's to bring back, under its own
        // rules (the setting, the memory ceiling); a sweep would otherwise resume it, or start a new job when it is gone.
        // The row is found by the conversation or by the job's short id, since a /clear typed in its terminal gives the
        // job's row a conversation the record does not know.
        && listed.Where(agent => agent.SessionId == record.SessionId || agent.ShortId.GetValueOrDefault("") == record.JobShortId).ToList()
            is { Count: > 0 } rows && rows.Any(row => row.HasProcess) && !rows.Any(row => row.Busy || row.WaitsOnPrompt)
        && record is { Question: null, Replying: false, Answer: null, Unread: false }
        && (record.Messages is not { Count: > 0 } messages || now - messages[^1].At >= UserQuiet)
        && !windowOpen
        && sinceLastInput < Every
        && !held;

    /// <summary>
    /// The open tasks that name another open task's pull request (its link, or "repo #number" as the bar labels it) in
    /// their title, status line, question, description or comments, while neither links to the other (related, parent,
    /// duplicate). A task's own pull requests are not counted. Each pair once, by the first pull request found.
    /// </summary>
    public static IReadOnlyList<SharedPullRequest> SharedPullRequests(TaskBoard board)
    {
        var open = board.Tasks.Where(t => t.IsOpen).ToList();
        // A Done task's pull request has landed: nothing waits on it any more, so it is not an owner.
        var owners = open.Where(t => t.Status != TaskStatus.Done);
        // Each task's words read once: a board of 165 open tasks compares every one with every pull request.
        var words = open.ToDictionary(t => t.Id, Words);
        return owners
            .SelectMany(owner => owner.PullRequests.Select(link => (Owner: owner, Link: link)))
            .SelectMany(pr => open
                .Where(waiting => waiting.Id != pr.Owner.Id
                    && !waiting.PullRequests.Any(own => own.Key == pr.Link.Key)
                    && !Linked(waiting, pr.Owner)
                    && Mentions(words[waiting.Id], pr.Link))
                .Select(waiting => new SharedPullRequest(waiting, pr.Owner, pr.Link)))
            // Each pair once, also when each task names the other's pull request.
            .DistinctBy(pair => pair.Waiting.Id.CompareTo(pair.Owner.Id) < 0 ? (pair.Waiting.Id, pair.Owner.Id) : (pair.Owner.Id, pair.Waiting.Id))
            .ToList();
    }

    /// <summary>
    /// The sweep's message: the manager's first turn in its fresh conversation (see the header's "WHAT").
    /// <paramref name="inspection"/> is the task inspector's section (TaskInspection.Section, task 9a61011a), empty when
    /// it found nothing; it goes after the shared pull requests, before the closing rules.
    /// </summary>
    public static string Message(TaskBoard board, string inspection = "")
    {
        var pairs = SharedPullRequests(board);
        var text = new StringBuilder()
            .AppendLine($"{Opening} This is a fresh conversation: Deskbar clears you every {Every.TotalHours:0} hours, when the user is not talking to you, so you look over the whole board with a clear head.")
            .AppendLine("Run task overview once, then task show only for the tasks you need. Look for what no single task can show:")
            .AppendLine("- Stuck sessions: in progress with no movement for hours, or a status line that has not changed for a long time. Nudge each with one comment (task comment <id> -).")
            .AppendLine("- Silent sessions: handed back to the user with nothing asked. Nudge them as on a wake.")
            .AppendLine("- Sessions that collide or do the same work: two tasks changing the same code, or the same change twice. Link them (task relate <id> <other-id>) and comment on the newer one.")
            .AppendLine("- Tasks that overlap: one waiting on another's pull request, or two that look like one job.");
        if (pairs.Count > 0)
        {
            text.AppendLine("Deskbar found tasks naming another task's pull request without a link between them. Link each that really waits on the other with task relate <id> <other-id>:");
            pairs.Take(PairsListed).ToList().ForEach(pair => text.AppendLine(
                $"- {Short(pair.Waiting)} \"{pair.Waiting.Title}\" names {pair.Link.Label}, the pull request of {Short(pair.Owner)} \"{pair.Owner.Title}\""));
            if (pairs.Count > PairsListed) text.AppendLine($"- and {pairs.Count - PairsListed} more like these; the overview shows them.");
        }
        // The inspector's findings (task 9a61011a): problems Deskbar found without a model, each with what to do.
        text.Append(inspection);
        return text
            .AppendLine("Never close a task or mark one a duplicate. Two tasks that look like one job go to the user: one task ask naming every such pair, once.")
            .Append("End with one line: what you did, or \"Sweep: nothing found.\"")
            .ToString();
    }

    static string Short(TaskItem task) => task.Id.ToString()[..8];

    // Whether either task already points at the other, by any of the board's links.
    static bool Linked(TaskItem a, TaskItem b) =>
        a.Related.Contains(b.Id) || b.Related.Contains(a.Id)
        || a.ParentId == b.Id || b.ParentId == a.Id
        || a.DuplicateOf == b.Id || b.DuplicateOf == a.Id;

    // Everything a task says in its own words, where a session or the user names what it waits on.
    static string Words(TaskItem task) => string.Join("\n",
        new[] { task.Title, task.StatusLine, task.Question.GetValueOrDefault(""), task.Description }
            .Concat(task.Comments.Select(comment => comment.Markdown)));

    // The pull request's link, or its bar label ("stock-deploy #606", also "stock-deploy#606"), as a whole word: "#60"
    // never matches "#606". A bare "#606" is not enough, since every repository has one. The label carries no owner, so a
    // same-named repository of another owner matches too; "otherorg/stock-deploy #606" does not, by the '/' before it.
    // The manager judges each pair before it links anything.
    static bool Mentions(string words, PullRequestLink link) =>
        AskedPullRequests.In(words).Any(found => found.Key == link.Key)
        || Regex.IsMatch(words, $@"(?<![\w./-]){Regex.Escape(link.Repo)}\s?#{link.Number}(?!\d)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
