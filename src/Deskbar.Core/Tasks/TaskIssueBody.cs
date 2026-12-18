using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// What the body renderer needs besides the task: the GitHub login written as the owner, the code repository when the
/// issue lives in a companion repository (null otherwise), and a lookup from a task to its own Briefing issue, so a
/// related task or a subtask is a link when it has one. <c>Self</c> is the issue this body is written to, when it is
/// known: the body then opens with the "Start a Deskbar task" button for that very thread (spec, "The button"). A
/// brand-new issue has no address yet, so its first body has none and the writer's follow-up edit carries the button.
/// </summary>
public sealed record BodyContext(string Login, Maybe<string> CodeRepo, Func<Guid, Maybe<IssueLink>> BriefingOf, Maybe<IssueLink> Self = default);

/// <summary>An issue as the writer's look for an earlier one reads it (TaskIssueBody.ParseFound): where, its title and body, and whether closed.</summary>
public sealed record FoundIssue(IssueLink Link, string Title, string Body, bool Closed);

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

    // Anything that names a file on this PC or a machine on its network (final review F7 widened it), in this order:
    //   - file:// URLs;
    //   - a drive path under Users, home or Program Files, whose folder names may hold spaces ("C:\Users\Jane Doe\...",
    //     "C:\Program Files (x86)\My App\..."): a folder with spaces counts only while a separator follows it, so the path
    //     stops at its last part and the prose after it ("... notes.txt for details") survives;
    //   - any other drive path, with a backslash or a forward slash ("C:\x", "C:/x"); the drive letter must not follow a
    //     letter or digit, or "http://" would read as the drive "p:/";
    //   - a Git Bash drive path ("/c/Users/..."): one letter between two slashes, something after it, and the lookbehind
    //     keeps a URL ("github.com/c/d", "http://c/d"), a relative path ("src/a/b", "./c/x") and a markdown link
    //     target ("[readme](/d/readme.md)", a link on the issue's own site) out of it;
    //   - UNC paths ("\\server\share\...").
    static readonly Regex LocalPath = new(
        @"file://[^\s)>\]]*"
        + @"|(?<![A-Za-z0-9])[A-Za-z]:[\\/](?:Users|home|Program Files(?: \(x86\))?)(?:[\\/][\w.()-]+(?: [\w.()-]+)*(?=[\\/]))*[\\/]?[^\s)>\]]*"
        + @"|(?<![A-Za-z0-9])[A-Za-z]:[\\/][^\s)>\]]*"
        + @"|(?<![\w:/.])(?:(?<!\]\()|(?=/[A-Za-z]/(?:Users|home)/))/[A-Za-z]/[^\s)>\]]+"
        + @"|\\\\[^\s\\]+\\[^\s)>\]]*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A user's folder name left in text after LocalPath ("/home/jane/...", "/Users/jane/..." from a Mac or Linux box): the
    // name goes. The separator before it must not follow a word character, a dot, a colon or another slash, so a URL path
    // ("github.com/home/x") is left alone.
    static readonly Regex UserFolder = new(
        @"(?<![\w.:/])[\\/](?:Users|home)[\\/][^\s\\/)>\]]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // "<!--" in free text would open an HTML comment that hides everything after it on GitHub, State and the hidden
    // marker lines included (final review F4). A zero-width space between the dashes renders the same and opens nothing.
    const string CommentOpen = "<!--";
    const string CommentOpenNeutral = "<!-\u200B-";

    /// <summary>GitHub refuses an issue title over 256 characters.</summary>
    public const int MaxTitle = 256;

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
    // text, local paths and file URLs become a placeholder, a user's folder name becomes "(user)", "<!--" is neutralised
    // so free text cannot hide the rest of the body (final review F4), and an @name gets a zero-width space after the @ so
    // it renders the same but notifies nobody (Deskbar rewrites the body, and colleagues watch these repositories).
    static string Scrub(string text) =>
        Mention.Replace(
            UserFolder.Replace(
                LocalPath.Replace(ImgTag.Replace(Image.Replace(text, m => m.Groups["alt"].Value), ""), "(local file)"),
                "(user)")
            .Replace(CommentOpen, CommentOpenNeutral, StringComparison.Ordinal),
            "@\u200B");

    /// <summary>
    /// The issue's title (final review F6): the task title's first non-blank line, scrubbed as free text is, its whitespace
    /// collapsed, and cut to GitHub's 256 characters. The one title the writer creates and edits with, hashes and records,
    /// so a two-line or overlong task title never fails a write or reads as a rename on every tick.
    /// </summary>
    public static string Title(TaskItem task) =>
        Whitespace.Replace(Scrub(task.Title.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? ""), " ").Trim() is var one
            && one.Length > MaxTitle
            ? one[..(char.IsHighSurrogate(one[MaxTitle - 2]) ? MaxTitle - 2 : MaxTitle - 1)] + "\u2026"
            : one.Length > 0 ? one : $"Task {TaskLink.Short(task.Id)}";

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
        string.Join("\n\n", (string[])
        [
            KeptBy,
            .. context.Self.HasValue ? new[] { TaskLink.StartButton(context.Self.Value) } : [],
            TaskLink.Markdown(task.Id),
            "## Brief\n\n" + briefText,
            "## Context and decisions\n\n" + ContextText(task),
            "## State\n\n" + string.Join("\n", StateLines(task, board, context)),
            Hidden(task, context),
        ]) + "\n";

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

        // PullRequestLink records no state (merged, closed, open), so each link stands alone. The bare URL, not a labelled
        // link: GitHub renders a bare pull request URL in an issue as a reference with its state (open, merged, closed),
        // which a [label](url) link would hide (final review, minors).
        foreach (var pr in task.PullRequests)
            yield return $"- Pull request: {pr.Url}";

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

    // FINDING AN ISSUE DESKBAR MAY ALREADY HAVE OPENED (final review F4, ruling R6). A create whose answer was lost (a gh
    // timeout after GitHub made the issue, or a restart mid-call) must not become a second issue, so the writer looks for
    // one before it creates again. These are the pieces of that look that need no gh: the path of the list, the jq that
    // turns GitHub's answer into one line per issue, the parse, and the marker test.

    /// <summary>What a found issue's look is turned into, one JSON line per issue (pull requests flagged, and left out).</summary>
    public const string FoundJq = "{number, title, body, state, pr: (.pull_request != null)}";

    /// <summary>
    /// The REST path of the issues <paramref name="login"/> opened in <paramref name="repo"/>, open and closed, newest first
    /// (GitHub's default order): one page of 100 is enough, since the issue looked for was opened by the last create.
    /// The list, not search: search is indexed with a delay and has its own, smaller rate limit.
    /// </summary>
    public static string CreatedByPath(string repo, string login) =>
        $"repos/{repo}/issues?creator={Uri.EscapeDataString(login)}&state=all&per_page=100";

    /// <summary>
    /// gh's answer through <see cref="FoundJq"/> (one object per line, for a list or one issue) as found issues of
    /// <paramref name="repo"/> ("owner/repo"); pull requests are left out. A line that does not read fails the whole
    /// answer: a list read in part could miss the issue looked for, and a second issue would follow.
    /// </summary>
    public static Result<IReadOnlyList<FoundIssue>> ParseFound(string repo, string lines)
    {
        var parts = repo.Split('/');
        if (parts.Length != 2) return Result.Failure<IReadOnlyList<FoundIssue>>($"'{repo}' is not an owner/repo");
        try
        {
            return Result.Success<IReadOnlyList<FoundIssue>>(lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line =>
                {
                    using var document = System.Text.Json.JsonDocument.Parse(line);
                    var e = document.RootElement;
                    var text = (string name) => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()! : "";
                    return (Pr: e.TryGetProperty("pr", out var pr) && pr.ValueKind == System.Text.Json.JsonValueKind.True,
                        Issue: new FoundIssue(new IssueLink(parts[0], parts[1], e.GetProperty("number").GetInt32()), text("title"), text("body"), text("state") == "closed"));
                })
                .Where(x => !x.Pr)
                .Select(x => x.Issue)
                .ToArray());
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return Result.Failure<IReadOnlyList<FoundIssue>>($"gh answered something unexpected for the issues of {repo}: {e.Message}");
        }
    }

    // The hidden lines Hidden writes, as they are read back.
    static readonly Regex HiddenLine = new(@"^<!-- deskbar:(?:task|repo) [^ ]+ -->$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether <paramref name="body"/> is the issue Deskbar wrote for task <paramref name="id"/>: its TRAILING hidden lines
    /// (the block of <c>&lt;!-- deskbar:... --&gt;</c> lines at the very end, as <see cref="Render"/> writes them) carry
    /// <c>&lt;!-- deskbar:task id --&gt;</c>. A marker quoted anywhere earlier in the body (a description pasting another
    /// issue's body, say) is never taken: adopting the wrong issue would overwrite someone's work.
    /// </summary>
    public static bool CarriesMarker(string body, Guid id) =>
        TrailingHiddenLines(body).Contains($"<!-- deskbar:task {id} -->");

    // The block of hidden lines at the very end of a body, as the one reader of it (CarriesMarker, CodeRepoOf and TaskIdOf
    // all go through here, so a marker quoted earlier in the text is never taken by any of them).
    static IEnumerable<string> TrailingHiddenLines(string body) =>
        body.Replace("\r\n", "\n").TrimEnd().Split('\n')
            .Reverse()
            .Select(l => l.Trim())
            .TakeWhile(l => HiddenLine.IsMatch(l));

    // The value of the trailing hidden line of one kind ("task" or "repo"), if there is one.
    static Maybe<string> TrailingValue(string body, string kind) =>
        TrailingHiddenLines(body)
            .Select(l => Regex.Match(l, $@"^<!-- deskbar:{kind} ([^ ]+) -->$", RegexOptions.CultureInvariant))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .FirstOrDefault() is { } value ? value : Maybe<string>.None;

    // owner/repo with GitHub's name characters, so a hand-edited or hostile marker is never trusted as a repository.
    static readonly Regex RepoName = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The code repository a companion issue names in its trailing <c>&lt;!-- deskbar:repo owner/repo --&gt;</c> line, lower
    /// case; None when there is no such line in the trailing block or its value is not an <c>owner/repo</c>. Placement
    /// goes by this repository, not by the companion one the issue lives in (spec 2026-12-10-task-issue-design.md).
    /// </summary>
    public static Maybe<string> CodeRepoOf(string body) =>
        TrailingValue(body, "repo").Where(v => RepoName.IsMatch(v)).Select(v => v.ToLowerInvariant());

    /// <summary>The task id of the trailing <c>&lt;!-- deskbar:task id --&gt;</c> line; None when absent or not a Guid.</summary>
    public static Maybe<Guid> TaskIdOf(string body) =>
        TrailingValue(body, "task").Bind(v => Guid.TryParse(v, out var id) ? Maybe.From(id) : Maybe<Guid>.None);

    /// <summary>
    /// The task a thread's body comes from: the trailing <c>deskbar:task</c> marker of a task's companion issue
    /// (<see cref="TaskIdOf"/>), else the first whole task link in it (TaskLink.FirstFullIdIn), which a session puts atop
    /// every pull request and issue it opens. None when the body names no task.
    /// </summary>
    // ONE ID FOR ONE PIECE OF WORK ACROSS DESKBARS (Deskbar task 5af45e5c; Petre: "when picking up a task from gh, when it's
    // with other people, give it the same id, so that opening that task from gh with a deskbar link opens the task in my
    // and their deskbars"). Every Deskbar keeps its own board, so a colleague's pull request carried a link to a task on
    // THEIR PC, and clicking it here said "not on this PC" (tasks df176d67, e6290b03), while this PC's own task for the
    // same thread had another id. The take paths (TaskService.TakeThread through ClaudeInbox, TakeClicked through
    // TaskFromThread) now make the new task with this id when this board has no task with it (<see cref="SharedIdFor"/>),
    // so the one link in the thread opens the task on both PCs. When the id IS on this board the thread came from this
    // board's own work (or a task already took that id), and the new task is related to it instead.
    // WHICH LINK (review of this change): "near the top" is all the briefing asks of a session's own link, and the same
    // briefing has it write "Fixes [task ...]" lines naming OTHER tasks, often above it. So, in order: the companion
    // marker; the link on the head Deskbar writes atop a pull request (PullRequestButtons, the marker line and the line
    // after it, which carries the task's own link unless the body already had it); then the first link anywhere that no
    // Fixes line claims (FixLinks.InBody). A related-task line above the author's own link can still win the last step;
    // that only costs this PC the shared id, never a wrong close (FixLinks acts only on pull requests this board recorded).
    public static Maybe<Guid> LinkedTaskOf(string body)
    {
        var fixes = FixLinks.InBody(body);
        var rest = PullRequestButtons.WithoutHead(body);
        var head = rest.Length < body.Length ? body[..(body.Length - rest.Length)] : "";
        return TaskIdOf(body)
            .Or(() => TaskLink.FirstFullIdIn(head, fixes))
            .Or(() => TaskLink.FirstFullIdIn(body, fixes));
    }

    /// <summary>
    /// The id a task taken from a thread with <paramref name="body"/> is made with: the task the body comes from
    /// (<see cref="LinkedTaskOf"/>) when <paramref name="board"/> has no task with that id; None (a fresh id) otherwise.
    /// </summary>
    public static Maybe<Guid> SharedIdFor(string body, TaskBoard board) =>
        LinkedTaskOf(body).Where(id => board.Tasks.All(t => t.Id != id));

    /// <summary>
    /// The task on <paramref name="board"/> a thread with <paramref name="body"/> comes from (<see cref="LinkedTaskOf"/>),
    /// which a task taken from it is related to; None when the body names no task or names one this board does not hold.
    /// </summary>
    public static Maybe<Guid> RelatedOnBoard(string body, TaskBoard board) =>
        LinkedTaskOf(body).Where(id => board.Tasks.Any(t => t.Id == id));

    /// <summary>
    /// The repository the inbox places a thread by (lower case): the code repository its body names when it is a companion
    /// issue, else the thread's own repository.
    /// </summary>
    public static string PlacementRepo(IssueLink link, string body) =>
        CodeRepoOf(body).GetValueOrDefault($"{link.Owner}/{link.Repo}".ToLowerInvariant());

    /// <summary>
    /// Every repository the inbox may place a thread by, in the order it tries them (lower case, each once):
    /// <see cref="PlacementRepo"/> first, then the thread's own repository when that was a companion issue's code
    /// repository, then the repositories the body links (<see cref="LinkedRepos"/>), at most <see cref="MostLinked"/> of them.
    /// </summary>
    // WHY LINKED REPOSITORIES COUNT (Deskbar task 2ee391df): a tracker repository with no code, BackendAPITasks#4, had no
    // workspace and no session's checkout, so its task waited for its person with no Claude on it, while its body linked
    // EuroCredit.CRM2Alta.API, the code it was about, whose sessions ran in the Services workspace. The thread's own
    // repository still comes first: a link in a body is a weaker sign than where the thread lives.
    public static IReadOnlyList<string> PlacementRepos(IssueLink link, string body)
    {
        var own = new[] { PlacementRepo(link, body), $"{link.Owner}/{link.Repo}".ToLowerInvariant() }.Distinct(StringComparer.Ordinal).ToArray();
        return [.. own, .. LinkedRepos(body).Where(repo => !own.Contains(repo, StringComparer.Ordinal)).Take(MostLinked)];
    }

    /// <summary>How many linked repositories a placement tries, so a body pasting a long list costs a bounded number of reads.</summary>
    public const int MostLinked = 5;

    // A github.com link's first two path segments. The owner segment is checked against GitHub's own top-level pages
    // below, so github.com/orgs/x or an uploaded image (github.com/user-attachments/assets/...) is never taken as a repo.
    static readonly Regex RepoLink = new(@"https?://(?:www\.)?github\.com/([A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)/([A-Za-z0-9._-]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // GitHub's top-level paths that are not owners (a user or organisation cannot take these names).
    static readonly IReadOnlySet<string> NotOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "orgs", "organizations", "users", "settings", "user-attachments", "apps", "marketplace", "sponsors", "features",
        "topics", "collections", "notifications", "login", "about", "enterprise", "pulls", "issues", "search", "explore",
        "codespaces", "security", "site", "contact", "pricing", "readme", "trending", "advisories", "github-copilot",
    };

    /// <summary>
    /// The repositories <paramref name="body"/> links on github.com, lower case, in the order they first appear, each once.
    /// A trailing ".git" is dropped, so a clone URL counts as its repository.
    /// </summary>
    public static IReadOnlyList<string> LinkedRepos(string body) =>
        RepoLink.Matches(body)
            .Where(m => !NotOwners.Contains(m.Groups[1].Value))
            .Select(m => $"{m.Groups[1].Value}/{TrimGit(m.Groups[2].Value.TrimEnd('.'))}".ToLowerInvariant())
            .Where(repo => RepoName.IsMatch(repo))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    static string TrimGit(string repo) =>
        repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;

    // The words the task window uses for a status (TaskStatus's own comment).
    static string StatusWord(TaskStatus status) => status switch
    {
        TaskStatus.Backlog => "Backlog",
        TaskStatus.InProgress => "In progress",
        TaskStatus.WaitingOnYou => "Waiting on you",
        TaskStatus.Done => "Done",
        TaskStatus.WaitingOnOthers => "Waiting on others",
        _ => "Closed",
    };
}
