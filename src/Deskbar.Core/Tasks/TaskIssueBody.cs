using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// What the body renderer needs besides the task: the GitHub login written as the owner, the code repository when the
/// issue lives in a companion repository (null otherwise), and a lookup from a task to its own Briefing issue, so a
/// related task or a subtask is a link when it has one.
/// </summary>
public sealed record BodyContext(string Login, Maybe<string> CodeRepo, Func<Guid, Maybe<IssueLink>> BriefingOf);

// THE TASK ISSUE'S BODY (task issue, spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "What the issue says").
//
// Deskbar owns the body: it renders the task into markdown and overwrites whatever is there, so the first line says that
// edits made on GitHub are lost and points people to the comments. The body is pure text from a task and its board; this
// class never calls GitHub (the sync that writes it, and the hash that tells whether a write is needed, come later).
//
// What it holds, in order: the kept-by line, the task link, "Brief" (the task's description), "Context and decisions"
// (the session's `task brief`), and "State" (status, question, pull requests, deployments, parent, subtasks, related
// tasks, owner), then the hidden lines the sync finds the task by (`deskbar:task`, and `deskbar:repo` for a companion).
//
// What it never holds: the task's comments and its status log (the comments are the conversation, and they are mirrored
// to GitHub as comments, not as body text), and any local path. A description may carry markdown images that point at
// files on this PC; GitHub could not show them and the path says too much, so each image becomes its alt text.
public static class TaskIssueBody
{
    /// <summary>GitHub refuses an issue body over 65536 characters; this leaves room under it.</summary>
    public const int MaxBody = 65000;

    const string KeptBy = "_Kept by Deskbar from the task. Edits made here are overwritten; ask in the comments._";

    const string CutNote = "_Cut to fit GitHub's limit; the full text is on the task._";

    // ![alt](path): the alt text is all that survives. The path may hold balanced parentheses ("a (1).png").
    static readonly Regex Image = new(@"!\[(?<alt>[^\]]*)\]\((?:[^()]|\([^)]*\))*\)", RegexOptions.CultureInvariant);

    // An HTML image tag is dropped whole: its src can be a local path.
    static readonly Regex ImgTag = new(@"<img\b[^>]*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Anything that names a file on this PC or a machine on its network: file:// URLs, drive-letter paths, UNC paths.
    static readonly Regex LocalPath = new(
        @"file://[^\s)>\]]*|[A-Za-z]:\\[^\s)>\]]*|\\\\[^\s\\]+\\[^\s)>\]]*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // An @name followed by a letter or digit: it would notify that GitHub user.
    static readonly Regex Mention = new(@"@(?=[A-Za-z0-9])", RegexOptions.CultureInvariant);

    static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);

    // The longest value written into a State list item; keeps State small so only the Brief section can overflow.
    const int MaxValue = 300;

    public static string Render(TaskItem task, TaskBoard board, BodyContext context)
    {
        var description = Scrub(task.Description ?? "").Trim();
        var whole = Build(task, board, context, description);
        return whole.Length <= MaxBody ? whole : Build(task, board, context, Cut(task, board, context, description));
    }

    // The one scrub every free-text field goes through before it is written (review of task 4): images become their alt
    // text, local paths and file URLs become a placeholder, and an @name gets a zero-width space after the @ so it renders
    // the same but notifies nobody (Deskbar rewrites the body, and colleagues watch these repositories).
    static string Scrub(string text) =>
        Mention.Replace(
            LocalPath.Replace(ImgTag.Replace(Image.Replace(text, m => m.Groups["alt"].Value), ""), "(local file)"),
            "@\u200B");

    // A value for one list item: scrubbed, on one line (a newline would end the item and let a line start with # or -),
    // and cut to MaxValue.
    static string Value(string? text) =>
        Whitespace.Replace(Scrub(text ?? ""), " ").Trim() is var one && one.Length > MaxValue
            ? one[..(char.IsHighSurrogate(one[MaxValue - 2]) ? MaxValue - 2 : MaxValue - 1)] + "…"
            : one;

    /// <summary>SHA-256 of the UTF-8 body, its first 16 hex characters in lower case: what the sync compares to skip a write.</summary>
    public static string Hash(string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16].ToLowerInvariant();

    // Only the Brief section is shortened (spec: everything after it stays whole). The room it gets is what is left of
    // MaxBody once the rest of the body, with the cut note standing in for the description, is written.
    static string Cut(TaskItem task, TaskBoard board, BodyContext context, string description)
    {
        var room = MaxBody - Build(task, board, context, CutNote).Length - 2;
        var keep = Math.Clamp(room, 0, description.Length);
        // Never leave half of a surrogate pair at the cut.
        var end = keep > 0 && char.IsHighSurrogate(description[keep - 1]) ? keep - 1 : keep;
        return description[..end].TrimEnd() + "\n\n" + CutNote;
    }

    static string Build(TaskItem task, TaskBoard board, BodyContext context, string briefText) =>
        string.Join("\n\n", new[]
        {
            KeptBy,
            TaskLink.Markdown(task.Id),
            "## Brief\n\n" + briefText,
            "## Context and decisions\n\n" + ContextText(task),
            "## State\n\n" + string.Join("\n", StateLines(task, board, context)),
            Hidden(task, context),
        }) + "\n";

    static string ContextText(TaskItem task) =>
        task.Brief.TryGetValue(out var brief) && Scrub(brief.Text).Trim().Length > 0
            ? $"{Scrub(brief.Text).Trim()}\n\n_{brief.At.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC_"
            : "No context yet.";

    static IEnumerable<string> StateLines(TaskItem task, TaskBoard board, BodyContext context)
    {
        var line = Value(task.StatusLine);
        yield return $"- Status: {StatusWord(task.Status)}" + (line.Length > 0 ? $", {line}" : "");

        if (task.Question.TryGetValue(out var question) && Value(question).Length > 0)
            yield return $"- Open question: {Value(question)}";

        // PullRequestLink records no state (merged, closed, open), so each link stands alone; GitHub shows its state.
        foreach (var pr in task.PullRequests)
            yield return $"- Pull request: [{pr.Label}]({pr.Url})";

        foreach (var deployed in task.Deployed)
            yield return $"- Deployed: {deployed.Key}" + (Value(deployed.Note) is { Length: > 0 } note ? $", {note}" : "");

        // Only tasks that exist on the board are listed; a link to one that was deleted would name nothing.
        if (task.ParentId.TryGetValue(out var parentId) && board.Tasks.FirstOrDefault(t => t.Id == parentId) is { } parent)
            yield return $"- Parent: {Reference(parent, context)}";

        foreach (var child in board.Tasks.Where(t => t.ParentId == task.Id))
            yield return $"- Subtask: {Reference(child, context)}";

        foreach (var related in task.Related.Select(id => board.Tasks.FirstOrDefault(t => t.Id == id)).OfType<TaskItem>())
            yield return $"- Related: {Reference(related, context)}";

        yield return $"- Owner: {context.Login}";
    }

    // A task with an issue of its own is a link to it; any other is named by its short id and title.
    static string Reference(TaskItem task, BodyContext context) =>
        context.BriefingOf(task.Id).TryGetValue(out var issue)
            ? $"[{issue.Label}]({issue.Url}) {Value(task.Title)}"
            : $"task {TaskLink.Short(task.Id)}: {Value(task.Title)}";

    // The hidden lines the sync reads back: which task this issue is, and for a companion issue the code repository.
    static string Hidden(TaskItem task, BodyContext context) =>
        $"<!-- deskbar:task {task.Id} -->"
        + (context.CodeRepo.TryGetValue(out var repo) ? $"\n<!-- deskbar:repo {repo} -->" : "");

    // The words the task window uses for a status (TaskStatus's own comment).
    static string StatusWord(TaskStatus status) => status switch
    {
        TaskStatus.Backlog => "Backlog",
        TaskStatus.InProgress => "In progress",
        TaskStatus.WaitingOnYou => "Waiting on you",
        TaskStatus.Done => "Done",
        _ => "Closed",
    };
}
