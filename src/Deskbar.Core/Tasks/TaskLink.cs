using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A LINK TO A TASK that opens it in Deskbar when clicked (task 5016d533: "create a link to the task and include it in
// github pr / issues / elsewhere so that when i click on it, it opens the task in deskbar").
//
// Two forms, one id:
//
//   * deskbar://task/<id>, the protocol Deskbar registers on the PC (TaskLinkProtocol for the direct build, the
//     package manifest's windows.protocol for the Store one). Windows starts Deskbar.exe with the link, which hands
//     `task open <id>` to the running copy (ControlCommandLine.RunTaskLink) and the task opens in its own window.
//   * https://deskbar.app/task#<id>, the form that is WRITTEN anywhere. GitHub keeps only http and https links in a
//     pull request, issue or comment: rendered through its markdown API on 2026-11-26, [a](deskbar://task/...) came
//     back as the bare text "a", with no link at all, while the https one stayed a link. So what goes into a pull
//     request is the web form, and that page (site/task in the deskbar-site repository) hands the id on to the
//     deskbar: protocol in the browser. The id rides in the #fragment, which a browser never sends to a server.
//
// Both forms carry the whole id (a GUID), so a link can never become ambiguous as the board grows; the eight
// characters people see ("task 5016d533") are the link's TEXT, and an eight-character prefix is still accepted when
// read back, the way every other task command takes one.
public static class TaskLink
{
    // The URL scheme Deskbar registers, and the page that hands a web link to it.
    public const string Scheme = "deskbar";
    public const string WebPage = "https://deskbar.app/task";

    // The link to write in a pull request, an issue, a comment: anywhere that is not Deskbar itself.
    public static string Web(Guid id) => $"{WebPage}#{id:D}";

    // The link Windows hands to Deskbar.exe.
    public static string App(Guid id) => $"{Scheme}://task/{id:D}";

    // The short form every message uses for a task: the first eight characters of its id.
    public static string Short(Guid id) => id.ToString("D")[..8];

    // The markdown a session puts in a pull request or issue: [Deskbar task 5016d533](https://deskbar.app/task#...).
    public static string Markdown(Guid id) => $"[Deskbar task {Short(id)}]({Web(id)})";

    // The line a brief Deskbar writes for one of its own sessions (the usage and memory investigators) carries so that
    // the session links a task the way every other one does (task 26df738f: the memory investigator, told to add a
    // backlog task and nothing about linking it, wrote http://deskbar/task/<id>). The full skill's briefing says the
    // same at more length (ClaudeSkill), but these briefs are all such a session is sure to read. Both investigators'
    // allow lists carry `task link` so the line names a command they may run. It must be called WITHOUT --session: a
    // task command with --session goes to the session's own task forms, which have no link arm and refuse it, while
    // both briefs otherwise say to pass --session to every task command (review of this change).
    public static string BriefLine(string shim) =>
        $"To name a task in a reply, comment or question, link it exactly as `{shim} task link <task id>` prints it "
        + $"([Deskbar task 1a2b3c4d]({WebPage}#<full id>)); task link takes no --session. Never make a link up.";

    // deskbar://task/<id>, deskbar:task/<id> (Windows may pass either, and a browser sometimes drops the slashes),
    // with or without a trailing slash, and the web form https://deskbar.app/task#<id> (or /task/#<id>, www. too).
    //
    // Two forms nobody should write are read too, because sessions do write them (task 26df738f): the memory
    // investigator, briefed to add a backlog task but never told how to link one, put
    // [Cap WSL memory in .wslconfig](http://deskbar/task/7d16ec3b-...) in its reply, and the click took Petre to a
    // browser tab on a host that does not exist. So http(s)://deskbar/task/<id> (a one-label host, never a real site)
    // and the path form https://deskbar.app/task/<id> also open the task. The briefs now say to use `task link`.
    //
    // The id is a whole GUID or a start of one of at least eight hex digits, so nothing else that arrives through
    // the protocol is ever forwarded as a command argument.
    static readonly Regex LinkPattern = new(
        @"^(?:deskbar:(?://)?task/|https?://(?:(?:www\.)?deskbar\.app/task(?:/?#|/)|deskbar/task/))" +
        @"(?<id>[0-9a-f]{8}(?:-[0-9a-f]{4}){0,3}(?:-[0-9a-f]{12})?)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The task id a link names, lower case, as TaskBoard.Find takes it; None for anything that is not a task link.
    public static Maybe<string> TaskIdOf(string? link) =>
        link is { Length: > 0 } && LinkPattern.Match(Uri.UnescapeDataString(link.Trim())) is { Success: true } match
            ? match.Groups["id"].Value.ToLowerInvariant()
            : Maybe<string>.None;

    // A whole task id written as a web task link anywhere in a text, the form `task link` prints and every session puts
    // atop its pull requests and issues: https://deskbar.app/task#<guid> (or /task/#, /task/, www.). Only a WHOLE id
    // counts here, never an eight-character start: a start names a task only on a board that can complete it, and the
    // caller (FirstFullIdIn, Deskbar task 5af45e5c) wants an id it can give a new task as it stands.
    static readonly Regex FullWebLink = new(
        @"https?://(?:www\.)?deskbar\.app/task(?:/?#|/)(?<id>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})(?![0-9a-f-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The id of the first whole web task link in <paramref name="text"/> (a pull request's or issue's body), in reading
    /// order; None when it carries none. Sessions put their own task's link atop what they open, so in a colleague's
    /// thread the first one is the colleague's task for it (TaskIssueBody.LinkedTaskOf, Deskbar task 5af45e5c).
    /// </summary>
    // `except`: ids to pass over (review of Deskbar task 5af45e5c: the tasks a "Fixes [task ...]" line names, FixLinks.InBody,
    // which the briefing has sessions write in a pull request's body, often above their own link).
    public static Maybe<Guid> FirstFullIdIn(string? text, IReadOnlyCollection<Guid>? except = null) =>
        text is { Length: > 0 }
        && FullWebLink.Matches(text)
            .Select(m => Guid.TryParse(m.Groups["id"].Value, out var id) ? id : Guid.Empty)
            .FirstOrDefault(id => id != Guid.Empty && except?.Contains(id) != true) is var first
        && first != Guid.Empty
            ? first
            : Maybe<Guid>.None;

    // What a click on a link says when this PC's board has no task with its id (task df176d67). Every Deskbar keeps its
    // own board, and its sessions put their task's link atop each pull request and issue they open, so a colleague's
    // pull request carries a link to a task on THEIR PC. Petre merged one (gepha-geo/stock #730), clicked its link, and
    // got "No task with id ed73fae0-...", which read as a broken Deskbar rather than as a link that was never his.
    // Deskbar task e6290b03 (stock#790): the explanation alone still left him with "no task for this", although this PC
    // held one for the pull request; the button beside the link opens it (TaskFromThread.Holder), so the text says so.
    public static string NotOnThisPc(string id) =>
        $"Task {id[..Math.Min(8, id.Length)]} is not on this PC's Deskbar.\n\n"
        + "A task link opens its task on the PC whose Deskbar made it. A link in someone else's pull request or issue "
        + "names a task on their PC, so it opens only there.\n\n"
        + "To open this PC's own task for that pull request or issue, click the Start a Deskbar task button at its top: "
        + "it opens the task this PC already has for it, or makes one.\n\n"
        + "If the task was yours, it is no longer on this PC's task list.";

    // The same in one line, for the task window's problem line, where a task link clicked INSIDE Deskbar lands (TasksBoard's
    // OpenLink). It showed the board's bare "No task with id ...", which NotOnThisPc was written to replace (review of
    // Deskbar task e6290b03: reviewers' reviews now carry their own task's link, so the author's PC meets such links more).
    public static string NotOnThisPcLine(string id) =>
        $"Task {id[..Math.Min(8, id.Length)]} is not on this PC's Deskbar: a link from someone else's pull request or issue "
        + "names a task on their PC. Its Start a Deskbar task button opens this PC's own task for it.";

    // THE "START A DESKBAR TASK" BUTTON (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button").
    // A button atop a GitHub issue or pull request names that THREAD, not a task: a click makes a task from it, or
    // opens the one that already holds it. Same two forms as a task link, because GitHub keeps only https links:
    //   * https://deskbar.app/new#<thread url>, what is written in the thread (the page hands it on to the protocol);
    //   * deskbar://new/<escaped thread url>, what Windows hands to Deskbar.exe.
    public const string NewPage = "https://deskbar.app/new";

    // The link to write in a thread.
    public static string NewWeb(IssueLink thread) => $"{NewPage}#{thread.Url}";

    // The link Windows hands to Deskbar.exe: the thread url is escaped once, so its slashes and colon survive the trip.
    public static string NewApp(IssueLink thread) => $"{Scheme}://new/{Uri.EscapeDataString(thread.Url)}";

    // The button markdown: an image (the badge on the site) that links to the new page with the thread.
    public static string StartButton(IssueLink thread) =>
        $"[![Start a Deskbar task](https://deskbar.app/badge/start-task.svg)]({NewWeb(thread)})";

    // deskbar://new/ or deskbar:new/ (a browser sometimes drops the slashes), up to the escaped thread url. The prefix
    // is optional so the bare GitHub url is accepted as well.
    static readonly Regex NewPrefix = new(@"^deskbar:(?://)?new/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Only a GitHub issue or pull request, anchored: no other host, no query, no fragment, no trailing path.
    // Case-insensitivity is scoped to the scheme, host and kind with (?i:...) and NOT set on the whole pattern: under
    // IgnoreCase the character classes [A-Za-z] also match look-alikes such as the Kelvin sign (U+212A), which would
    // let a non-ASCII owner through into the url Task 4 hands to gh. A repo of "." or ".." is refused by the
    // lookahead, so the canonical url never carries a dot segment. The number starts at 1: thread 0 does not exist.
    static readonly Regex ThreadPattern = new(
        @"^(?i:https)://(?i:github\.com)/(?<owner>[A-Za-z0-9-]+)/(?!\.{1,2}/)(?<repo>[A-Za-z0-9._-]+)/(?<kind>(?i:issues|pull))/(?<n>[1-9][0-9]*)$",
        RegexOptions.CultureInvariant);

    // The thread a new link names; None for anything else. The text is decoded EXACTLY ONCE: a second decode is how a
    // double-encoded link (https%253A...) would turn into something the pattern accepts, so what still holds a '%'
    // after the one decode is refused outright. Owner and repo are lower-cased, as IssueLink.Key compares them.
    public static Maybe<IssueLink> ThreadOf(string? link) =>
        link is { Length: > 0 }
        && Uri.UnescapeDataString(NewPrefix.Replace(link.Trim(), "")).Trim() is var url
        && !url.Contains('%')
        && ThreadPattern.Match(url) is { Success: true } m
        && int.TryParse(m.Groups["n"].Value, out var number)
            ? new IssueLink(
                m.Groups["owner"].Value.ToLowerInvariant(),
                m.Groups["repo"].Value.ToLowerInvariant(),
                number,
                m.Groups["kind"].Value.Equals("pull", StringComparison.OrdinalIgnoreCase) ? IssueKind.PullRequest : IssueKind.Issue)
            : Maybe<IssueLink>.None;

    // Whether a link opens a task, the web form included: Deskbar's own markdown opens it directly rather than going
    // out to the browser and back (MarkdownBlocks).
    public static bool Is(string? link) => TaskIdOf(link).HasValue;
}
