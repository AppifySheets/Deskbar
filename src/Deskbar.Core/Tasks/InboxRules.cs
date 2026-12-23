using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE CLAUDE INBOX, ITS PURE RULES (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "The flow" steps 6-9 and "Rules"; plan docs/superpowers/plans/2026-12-10-pr-comment-inbox.md, Task 1).
//
// A colleague (or one's own other session) hands a question or a piece of work to this person's Claude by assigning an
// issue or a pull request to their GitHub login with the label `claude`, or, for a team intake repository, by filing an
// issue with the label and no assignee. Once a minute the inbox asks GitHub for those threads and, for each one, either
// wakes the task that already holds it, or makes a new task and a capped session for it, or leaves it.
//
// One login can run Deskbar on several PCs, each with its own board, so the PC that takes a thread says so on the
// thread first: a claim comment whose hidden first line names the PC (WorkspaceManager.MachineId). When two PCs claim in
// the same minute, the claim with the lowest comment id wins on both; the loser deletes its claim and leaves the thread.
//
// Nothing here runs a process: GitHubCli asks gh, the inbox poll decides when, TaskService keeps the memory. These are
// the rules, tested without GitHub.
public static class InboxRules
{
    /// <summary>
    /// Whether the inbox takes <paramref name="thread"/> to review someone else's work: it is a pull request and its author is
    /// not <paramref name="me"/>, this machine's own GitHub login (<see cref="TaskIssue.Reviews"/>).
    /// </summary>
    // Deskbar task 7e033766 (stock #757): the PR's author has a Deskbar of their own, whose task holds the pull request as
    // Author and writes the author marker. The reviewer's task must write the other one, or each side takes the other's
    // comments for its own. The thread's author is the pull request's (gh's `.user.login`, ThreadsJq). One's own pull
    // request taken by the inbox (a colleague assigned it back with a question) is still answered for, as before.
    public static bool Reviews(InboxThread thread, string me) =>
        thread.Link.Kind == IssueKind.PullRequest && !string.Equals(thread.Author, me, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The --jq that turns gh's list of issues (the inbox query or a team intake query) into one JSON line per thread, as
    /// <see cref="ParseThreads"/> reads them. The issues API serves pull requests too; the html_url tells them apart.
    /// </summary>
    public const string ThreadsJq = ".[] | {url: .html_url, title, body, author: .user.login, association: .author_association, updated: .updated_at}";

    /// <summary>
    /// The --jq that turns a thread's events (<c>repos/o/r/issues/n/events</c>) into one JSON line per assignment, as
    /// <see cref="AssignerOf"/> reads them: who was assigned, who assigned them, and whether that was a bot.
    /// </summary>
    //
    // Who assigned is the event's `assigner`, never its `actor`: on an `assigned` event GitHub gives the ASSIGNEE as the
    // actor (Deskbar-reports #195, measured on live events 2026-12-23). Read from the actor, every thread looks assigned
    // by its own assignee, which misnames the asker, lets a bot's assignment past the gate and makes ClaudeInbox.Contested
    // take every assigned thread for a self-assigned intake issue.
    public const string AssignJq = ".[] | select(.event == \"assigned\") | {assignee: .assignee.login, assigner: .assigner.login, type: .assigner.type}";

    // The claim's hidden first line. The PC id is WorkspaceManager.MachineId(), a Guid this machine keeps in its state;
    // a Guid rather than the machine name because two PCs can share a name, and a name can change.
    const string ClaimPrefix = "<!-- deskbar:claim ";
    const string ClaimSuffix = " -->";

    static readonly Regex ClaimLine = new(@"^<!-- deskbar:claim (?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}) -->$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// gh's answer to an inbox or intake query through <see cref="ThreadsJq"/>: one thread per line, its kind from its
    /// url (<see cref="TaskIssues.Thread"/>). A line that does not read, or whose url is no issue or pull request, is left
    /// out: a thread the inbox cannot read it cannot take, and the next minute's look asks again. A team intake answer
    /// (<paramref name="intake"/>) keeps its issues only: GitHub's issues endpoint lists pull requests too, and a pull
    /// request with the label and no assignee is somebody's work in review, not a request filed for the team.
    /// </summary>
    public static IReadOnlyList<InboxThread> ParseThreads(string jqLines, bool intake) =>
        jqLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => ReadThread(line, intake))
            .Where(thread => thread.HasValue)
            .Select(thread => thread.Value)
            .Where(thread => !intake || thread.Link.Kind != IssueKind.PullRequest)
            .ToArray();

    static Maybe<InboxThread> ReadThread(string line, bool intake)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var e = json.RootElement;
            return TaskIssues.Thread(Text(e, "url")).TryFirst()
                .Bind(link => DateTimeOffset.TryParse(Text(e, "updated"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updated)
                    ? Maybe.From(new InboxThread(link, Text(e, "title"), Text(e, "body"), Text(e, "author"), Text(e, "association"), updated, intake))
                    : Maybe<InboxThread>.None);
        }
        catch (JsonException)
        {
            return Maybe<InboxThread>.None;
        }
    }

    // A string property, or "" when it is missing or not a string (an issue with no body has "body": null).
    static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    /// <summary>
    /// The claim comment this PC posts on a thread before it makes a task for it: a hidden marker line naming the PC, then
    /// the line people read on GitHub, "Taken by {login}'s Deskbar on {machine}.".
    /// </summary>
    // DESKBAR, NOT CLAUDE (Deskbar-reports #149, gepha-geo/intra-db#12): the line said "Taken by petre-c's Claude on
    // DESKTOP-EUMPUNP", and the session's own reply a minute later said it ran on IT-PC094, a server. Both were true: the
    // machine named here is the PC whose inbox claimed the thread and keeps the task, while the task's Claude session may
    // run on any paired server (HostedStarts). Naming the Deskbar keeps the line true wherever the session runs. Only the
    // marker line above is ever parsed (ClaimOf reads the first line), so the wording is free to change.
    public static string ClaimBody(Guid machineId, string login, string machine) =>
        $"{ClaimPrefix}{machineId:D}{ClaimSuffix}\nTaken by {login}'s Deskbar on {machine}.";

    /// <summary>
    /// The PC a claim comment names, read from its FIRST line only (leading blank space aside): a comment that quotes a
    /// claim further down is no claim.
    /// </summary>
    public static Maybe<Guid> ClaimOf(string body) =>
        body.TrimStart().Split('\n', 2)[0].Trim() is var first && ClaimLine.Match(first) is { Success: true } m
            ? Maybe.From(Guid.Parse(m.Groups["id"].Value))
            : Maybe<Guid>.None;

    /// <summary>
    /// The claim that wins a thread: of the comments that carry a claim and are written under <paramref name="login"/>, or,
    /// when <paramref name="otherLogins"/> (a team intake issue), are trusted (<see cref="TaskIssues.Trusted"/>, so a
    /// stranger cannot block a thread by writing the marker), the one with
    /// the lowest id. GitHub hands out comment ids in order, so on every PC this is the same comment, whatever order the
    /// PCs looked in.
    /// </summary>
    //
    // A claim under this very login counts like a trusted one. A private org membership reads as CONTRIBUTOR or NONE, so
    // two PCs on one such login would both ignore each other's claims (untrusted) and both take the thread. The login is
    // the person's own, so no stranger can write under it; every PC of the login ranks the same set of claims and agrees
    // on the winner.
    //
    // <paramref name="main"/> (Deskbar task ee1dd4d3): this PC's machine id and the time the person made it the login's MAIN
    // PC (MainPc, MainPcMark.SetAt), when it is. Only the main PC's inbox claims, so a claim under this very login by
    // ANOTHER machine written BEFORE that time is left over from before the person picked a main PC, not a rival (stock PR
    // 754: IT-PC094 claimed it on 2026-12-13, the main PC lost and left it alone for good, and the author's answer two days
    // later reached only IT-PC094's board, which nobody reads). Those claims are skipped here (LeftOverSince). One written
    // after it still counts: Start pressed on a PC that is not main, or a claim made in the minute before the old main PC
    // read the gist, is that PC's live work. One with no creation time counts too, since it cannot be told older. A claim
    // by another LOGIN counts only when <paramref name="otherLogins"/> is true, that is on a team intake issue, where a
    // colleague's main PC races this one for one unassigned issue and only one of them may have it.
    //
    // <paramref name="otherLogins"/> false (Deskbar task 443a40f4): a thread assigned to this login by name is this person's
    // to answer, whoever else it is assigned to. intra-db PR 14 was assigned to two people; the first one's PC claimed it
    // within seconds, and the second one's inbox, counting that claim, would have left the pull request alone for good. So
    // on an assigned thread only the claims under this very login compete (the PCs of one person still take it once), and
    // every assignee's Deskbar makes its own task. ClaudeInbox passes true only for an intake issue (InboxThread.Intake,
    // or one this PC assigned itself to this run).
    public static Maybe<IssueComment> EarliestClaim(IReadOnlyList<IssueComment> comments, string login, Maybe<MainSince> main = default,
        bool otherLogins = true) =>
        comments.Where(c => (SameLogin(c, login) || (otherLogins && TaskIssues.Trusted(c))) && ClaimOf(c.Body).HasValue && !LeftOver(c, login, main))
            .OrderBy(c => c.Id)
            .TryFirst();

    /// <summary>
    /// Where a left-over claim's hold on the thread ends, if the thread carries one (a claim under <paramref name="login"/>
    /// by another machine from before this PC became main, see <see cref="EarliestClaim"/>): the later of that claim and the
    /// newest comment or review under this login after it that is no claim and asks nothing (<see cref="Asks"/>), that is,
    /// the other PC's session's last word. The inbox takes the thread over only when something was asked after this time.
    /// None when there is no left-over claim.
    /// </summary>
    // Why not the claim's time alone (review of this change): a pull request is assigned, then asked about, and the other PC
    // claimed within a minute of the assignment, so the original question itself, or a closing "thanks", came after the
    // claim, and every finished leftover would have been taken over with a new session on the main PC's first tick. The
    // other PC's session answering moves the line past what it already handled; stock PR 754 still qualifies, as its author
    // answered the review two days later.
    public static Maybe<DateTimeOffset> LeftOverSince(IReadOnlyList<IssueComment> commentsAndReviews, string login, MainSince main, bool reviews = false) =>
        commentsAndReviews.Where(c => LeftOver(c, login, Maybe.From(main))).OrderBy(c => c.Id).TryFirst()
            .Map(claim => commentsAndReviews
                .Where(c => SameLogin(c, login) && ClaimOf(c.Body).HasNoValue && !Asks(c, login, reviews) && c.Created > claim.Created)
                .Select(c => c.Created!.Value)
                .Append(claim.Created!.Value)
                .Max());

    static bool SameLogin(IssueComment comment, string login) => string.Equals(comment.Login, login, StringComparison.OrdinalIgnoreCase);

    // A claim under this login by another machine, written before this PC became main.
    static bool LeftOver(IssueComment comment, string login, Maybe<MainSince> main) =>
        main.HasValue && SameLogin(comment, login) && comment.Created is { } created && created < main.Value.Since
        && ClaimOf(comment.Body).Map(id => id != main.Value.Me).GetValueOrDefault(false);

    /// <summary>
    /// Whether a comment asks this login's Claude something, and is no claim. Under another login it must be trusted
    /// (<see cref="TaskIssues.Trusted"/>, never a bot). Under this very login it counts with the asker marker
    /// (<see cref="TaskIssues.AskerMarker"/>, a pull request's asking side) or the business marker
    /// (<see cref="TaskIssues.BusinessMarker"/>, an issue's asking side): one's own other session asking. For that
    /// same-login case the association is not checked, only that it is no bot. On another login's pull request
    /// (<paramref name="reviews"/>, <see cref="Reviews"/>) a same-login comment never asks: it is this login's own review.
    /// </summary>
    //
    // Why no association check under this login: a private org membership reads as CONTRIBUTOR, which fails Trusted, yet
    // nobody else can write under this login, and the marker says which side wrote. An issue's asking side writes the
    // business marker (OwnMarker of Filed), so asker alone left every same-login follow-up on an issue uncounted.
    //
    // KNOWN TRADE-OFF: any trusted comment from another login after a close ("thanks", "LGTM") counts as a new question
    // and takes the thread again; the inbox cannot tell a question from a courtesy, and missing a real question is worse.
    //
    // Deskbar task 7e033766: a review the inbox took writes the asker marker under this login (TaskIssue.Reviews), so
    // without `reviews` the reviewer's own verdict, posted after its task closed, took the thread again and started a
    // second review on its own words. On a pull request this login did not write, the same-login asker is that reviewer.
    public static bool Asks(IssueComment comment, string login, bool reviews = false) =>
        !comment.Bot && !comment.Login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) && ClaimOf(comment.Body).HasNoValue
        && (string.Equals(comment.Login, login, StringComparison.OrdinalIgnoreCase)
            // The marker line, first or last (TaskIssues.MarkerOf, Deskbar-reports #60).
            ? !reviews && (TaskIssues.HasMarker(comment.Body, TaskIssues.AskerMarker) || TaskIssues.HasMarker(comment.Body, TaskIssues.BusinessMarker))
            : TaskIssues.Trusted(comment));

    /// <summary>
    /// Whether the thread carries a new question since <paramref name="since"/> (a closed holder's close): a comment that
    /// <see cref="Asks"/> and was written after it. A comment with no creation time does not count: it cannot be told new.
    /// </summary>
    //
    // Why (final branch review, finding 1): updated_at moves on anything, a bot's comment, a label edited, other people
    // talking review, a new commit. Taking a closed thread again on any of those started a session on nothing new. Only a
    // person on the other side writing after the close is a new request.
    public static bool AskedSince(IReadOnlyList<IssueComment> comments, string login, DateTimeOffset since, bool reviews = false) =>
        comments.Any(c => Asks(c, login, reviews) && c.Created is { } created && created > since);

    /// <summary>
    /// What the inbox does with one thread it sees, in this order: leave it when it is in <paramref name="leftAlone"/>
    /// (a claim this PC lost, or one the person dismissed); wake the open task that holds it on the receiving side
    /// (Author, Picked or Briefing) and has been claimed; skip it while a click-made task waits for Start on it
    /// (<see cref="TaskItem.Unclaimed"/>); skip it when the holding task is closed and nothing moved on the thread since the close; offer
    /// to take it again (<see cref="InboxStep.TakeAgain"/>) when it moved after the close; take it otherwise.
    /// </summary>
    //
    // "Holding" is the receiving side only (spec "Rules", "What counts as already on a task"): the person's own pull
    // request (Author) or a thread taken before (Picked). A thread on an asking task (Filed or Asked) does not count, so
    // a session that assigns its own login still gets a receiving session instead of waking the asker (Review Focus 2).
    // An open holder always wins over a closed one: once a thread was taken again, the new task is the one that hears it.
    // Of several closed holders the latest closed decides, since that is the close the thread's activity is measured from.
    // TakeAgain is only the cheap first filter (no call): updated_at moves on anything (a bot's comment, a label, review
    // talk between others, a commit), so the inbox's look before it claims decides whether the move was a new question
    // (AskedSince); anything else is remembered as refused at that updated_at and costs no call until the thread moves.
    //
    // A CLOSED TASK THAT STILL HEARS ITS THREAD COMES BACK ITSELF (Deskbar task b33b9d9f, Petre: "my task should reawaken, even
    // from closed"): the issue watch reopens it on the next new comment (TaskService.IssueLooked), so the inbox must not make
    // a second task from that same comment. TakeAgain is left for the closed holders the watch does not follow
    // (TaskBoard.HearsAfterClose): the user's own pull request (Author) or a task's own issue (Briefing), a click-made task
    // never started, a duplicate, a thread that was closed on GitHub and reopened, and a task closed by an older build that
    // the watch has not looked at yet.
    //
    // A CLICK-MADE TASK NOT YET STARTED (task issue spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "A click-made
    // task not yet started"): the Start a Deskbar task button makes a task holding the thread as Picked, marked Unclaimed
    // when the thread is the inbox's to give, and starts nothing. Such a holder neither wakes (StartsNew would start the
    // session the link must not start) nor lets the thread be taken (a second task beside the one the click made). So an
    // OPEN Unclaimed holder never wakes, and the thread is skipped while one is open and no open claimed holder is: a
    // closed, claimed task from long ago must not turn the waiting click-made task into a TakeAgain. An open claimed holder
    // still wakes as before. A CLOSED Unclaimed holder (a click-made task closed without being started) is any closed
    // holder (review of Task 5, controller ruling): skipping for it would leave the thread alone on this PC for good, so the
    // TakeAgain rules (a new question asked since the close) apply to it. Start claims (ClaudeInbox.ClaimForStart) and
    // clears the mark (TaskService.Claimed), after which the task is an ordinary holder.
    public static InboxStep Decide(InboxThread thread, TaskBoard board, IReadOnlySet<string> leftAlone)
    {
        if (leftAlone.Contains(thread.Link.Key)) return new InboxStep.Skip("left alone on this PC");
        var holders = board.Tasks.Where(t => t.Issues.Any(i => i.Link.Key == thread.Link.Key && i.Side is IssueSide.Author or IssueSide.Picked or IssueSide.Briefing)).ToArray();
        // Past the first two answers no holder is open, so the closed rule below sees closed holders only, an Unclaimed one
        // (a click-made task closed without being started) among them like any other.
        return holders.Where(t => t.IsOpen && !t.Unclaimed).OrderByDescending(t => t.UpdatedAt).TryFirst() is { HasValue: true } open
            ? new InboxStep.Wake(open.Value.Id)
            : holders.Any(t => t.IsOpen && t.Unclaimed)
                ? new InboxStep.Skip("a click-made task waits for Start")
            : holders.Select(t => (Task: t, ClosedAt: ClosedAt(t))).OrderByDescending(x => x.ClosedAt).TryFirst() is { HasValue: true } closed
                // Any of them, not only the latest closed: that one may be a duplicate, and an earlier one the task that comes back.
                ? holders.Any(t => board.HearsAfterClose(t, thread.Link)) ? new InboxStep.Skip("its closed task hears the thread itself")
                : thread.UpdatedAt > closed.Value.ClosedAt
                    ? new InboxStep.TakeAgain(closed.Value.Task.Id, closed.Value.ClosedAt)
                    : new InboxStep.Skip("its task is closed and nothing moved on it since")
                : new InboxStep.Take();
    }

    // When a closed task closed: the latest StatusLog entry into Closed (TaskBoard logs every status change, TaskStatusLog),
    // or for a task closed before the log existed its UpdatedAt, which closing stamps (TaskBoard.Close).
    internal static DateTimeOffset ClosedAt(TaskItem task) =>
        task.StatusLog.Where(c => c.To == TaskStatus.Closed).Select(c => c.At).DefaultIfEmpty(task.UpdatedAt).Max();

    /// <summary>
    /// Who assigned the thread to <paramref name="login"/>: the assigner on the newest <c>assigned</c> event for that login
    /// (gh's answer through <see cref="AssignJq"/>, oldest first as GitHub lists events), when that is a person: its
    /// type is not Bot, its login does not end in "[bot]" and is not empty. None when there is no such event, it does not
    /// read, or a bot made it.
    /// </summary>
    //
    // Ruling (spec "Rules", "Who can hand work to a Claude", checked once per new thread): GitHub lets only triage access
    // or more add an assignee or a label, so a person's assignment already proves the access; no permission call is made.
    // A bot is refused even with access: CI and apps would otherwise hand sessions work on every run. The assigner is also
    // the name the task's first line and description give ("{assigner} assigned ... to your Claude."), so the same event
    // that admits the thread names who handed it over.
    public static Maybe<string> AssignerOf(string eventsJqLines, string login) =>
        eventsJqLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ReadAssignment)
            .Where(a => a.HasValue && string.Equals(a.Value.Assignee, login, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Value)
            .TryLast()
            .Where(a => !string.Equals(a.Type, "Bot", StringComparison.OrdinalIgnoreCase)
                && !a.Assigner.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
                && a.Assigner.Length > 0)
            .Map(a => a.Assigner);

    /// <summary>
    /// The first line on the thread of a task the inbox made (spec "The flow" step 8, plan Global Constraints):
    /// "{assigner} assigned [{repo} PR #{n}]({url}) to your Claude.", or "issue" for an issue.
    /// </summary>
    public static string TakenLine(IssueLink link, string assigner) =>
        $"{assigner} assigned [{link.Label}]({link.Url}) to your Claude.";

    /// <summary>
    /// What the taken line adds when no clone of <paramref name="repo"/> was found and the session starts in the folder that
    /// holds the user's clones instead (InboxPlacement step 4, Deskbar task 2ee391df): the session reads it on joining.
    /// </summary>
    public static string NoCloneLine(string repo, string folder) =>
        $"No clone of {repo} was found on this PC, so the session starts in {folder}: clone it there if the work needs its code.";

    /// <summary>
    /// The description of a task the inbox made: its <see cref="Heading"/> (the tracker key, the thread's number and
    /// link, who wrote it and who assigned it), then the question (the issue's body, or for a pull request the asker's
    /// newest comment, which the inbox hands in as the thread's body). An empty question leaves its paragraph out.
    /// <paramref name="nameOf"/> gives a login's profile name (PersonNames.Of); without one, people show by login.
    /// </summary>
    public static string TakenDescription(InboxThread thread, string assigner, Func<string, Maybe<string>>? nameOf = null) =>
        Described(Heading(thread, nameOf, Maybe.From(assigner)), thread.Body);

    /// <summary>
    /// The description of a task the Start a Deskbar task button made (TaskService.TakeClicked): its <see cref="Heading"/>
    /// with no assigner (nobody handed the thread to Claude), then the thread's body.
    /// </summary>
    public static string ClickedDescription(InboxThread thread, Func<string, Maybe<string>>? nameOf = null) =>
        Described(Heading(thread, nameOf, Maybe<string>.None), thread.Body);

    // The body loses the Start a Deskbar task button's head first (PullRequestButtons.WithoutHead, Deskbar task 6fa3e0a8):
    // it is GitHub's way back to Deskbar, not part of the request, and it filled the prompt line's excerpt of it.
    static string Described(string heading, string body) =>
        string.Join("\n\n", new[] { heading, PullRequestButtons.WithoutHead(body).Trim() }.Where(part => part.Length > 0));

    // A tracker's issue key: uppercase letters, then a dash and a number, either opening the title ("WEB-728 Prepared
    // downloads: ...") or in square brackets anywhere ("Fix the grid [GPH-12]"). Only there, because an uppercase token
    // in the middle of a title ("Handle UTF-8 BOM", "SHA-256") looks the same and is no key. The first one counts.
    static readonly Regex TrackerKey = new(@"^\s*\[?(?<key>[A-Z][A-Z0-9]{1,9}-\d+)\b|\[(?<key>[A-Z][A-Z0-9]{1,9}-\d+)\]", RegexOptions.CultureInvariant);

    /// <summary>The tracker key a thread's title names (WEB-728), or None.</summary>
    public static Maybe<string> TrackerKeyOf(string title) =>
        TrackerKey.Match(title) is { Success: true } match ? Maybe.From(match.Groups["key"].Value) : Maybe<string>.None;

    // The mark titles opened with before Deskbar task d7fe85a5: "GH-12". Read only to rename those (Renamed).
    const string OldMark = "GH-";

    /// <summary>
    /// THE TITLE OF A TASK MADE FROM A GITHUB THREAD opens with the thread's name, so the board tells the tasks that came in
    /// from GitHub (a colleague's request) from the ones the person typed (Deskbar task a642523f). The name was "GH-12" at
    /// first, and the person asked "gh-12 is what?" (d7fe85a5) and "why not stock- or something?" (ac05fbc9): it said neither
    /// the repository nor whether 12 is an issue or a pull request. It is now the name used everywhere else (GitHubNames):
    /// "stock PR #812 WEB-695: ...", also when the thread's own title carries a tracker key, which says which ticket it is.
    /// A long repository name takes more of a narrow line; the person chose knowing what it is over the room.
    /// A thread with no title is named by its name alone, since a blank title is refused. A title that already opens with
    /// this thread's name or its old mark never carries it twice.
    /// </summary>
    public static string TaskTitle(InboxThread thread) => Titled(thread.Link, thread.Title);

    /// <summary>A title that opens with this thread's old "GH-12" mark, with the thread's name in its place; None for any other.</summary>
    public static Maybe<string> Renamed(IssueLink link, string title) =>
        After($"{OldMark}{link.Number}", title.Trim()).Map(_ => Titled(link, title));

    static string Titled(IssueLink link, string title)
    {
        var words = title.Trim();
        var rest = After($"{OldMark}{link.Number}", words).Or(() => After(link.Label, words)).GetValueOrDefault(words);
        // "stock#773" was the whole title of a thread without one, behind the old mark.
        return rest.Length == 0 || rest.Equals($"{link.Repo}#{link.Number}", StringComparison.OrdinalIgnoreCase) ? link.Label : $"{link.Label} {rest}";
    }

    // What follows `name` when the title opens with it as a whole word (possibly nothing); None when it does not.
    static Maybe<string> After(string name, string title) =>
        title.StartsWith(name, StringComparison.OrdinalIgnoreCase) && (title.Length == name.Length || title[name.Length] == ' ')
            ? Maybe.From(title[name.Length..].Trim())
            : Maybe<string>.None;

    /// <summary>
    /// A person as a task names them: "Full Name (login)" when their GitHub profile has a name, else the login alone. A
    /// name that only repeats the login is left out.
    /// </summary>
    public static string Person(string login, Maybe<string> name) =>
        name.Map(n => n.Trim())
            .Where(n => n.Length > 0 && !string.Equals(n, login, StringComparison.OrdinalIgnoreCase))
            .Match(n => $"{n} ({login})", () => login);

    /// <summary>
    /// THE FIRST LINE OF A TASK MADE FROM A GITHUB THREAD (Deskbar task a9ade916: "include people's names in the task
    /// description, and a pr number alongside the issue number"). It used to be the bare url, then for the inbox's take
    /// "Assigned to your Claude by login.", so the board showed neither the pull request's number beside the tracker key
    /// the title carries nor who the people were. Now one line holds both:
    /// "WEB-728 · [stock PR #773](url) by Full Name (login), assigned to your Claude by Full Name (login)."
    /// The key is left out when the title names none, the author when GitHub gave none, the assigner when there is none
    /// (a click) and, when the assigner is the author, the second name is not repeated ("assigned to your Claude by them").
    /// The url stays in the line, inside the link, so everything that looked for it in the description still finds it.
    /// </summary>
    public static string Heading(InboxThread thread, Func<string, Maybe<string>>? nameOf, Maybe<string> assigner)
    {
        var named = nameOf ?? (_ => Maybe<string>.None);
        var key = TrackerKeyOf(thread.Title).Match(k => $"{k} · ", () => "");
        var author = thread.Author.Length > 0 ? $" by {Person(thread.Author, named(thread.Author))}" : "";
        var assigned = assigner.Where(a => a.Length > 0).Match(
            a => string.Equals(a, thread.Author, StringComparison.OrdinalIgnoreCase) && author.Length > 0
                ? ", assigned to your Claude by them"
                : $"{(author.Length > 0 ? "," : ":")} assigned to your Claude by {Person(a, named(a))}",
            () => "");
        return $"{key}[{thread.Link.Label}]({thread.Link.Url}){author}{assigned}.";
    }

    /// <summary>
    /// The nudge for an open task that already holds a thread on the receiving side when the thread comes (back) into the
    /// inbox (spec step 7, ruling 3 of the plan's ledger): it names the thread and who assigned it, and carries no comment
    /// text, so a wake costs no look; the comment watch delivers what is said on the thread. Nobody is named: who assigned
    /// it is asked once per arrival only as a gate (a bot's assignment wakes nothing), and the thread's author is not
    /// necessarily the assigner.
    /// </summary>
    public static string WakeLine(InboxThread thread) =>
        $"[{thread.Link.Label}]({thread.Link.Url}) was assigned to your Claude again. Read the thread for what is asked and answer there.";

    static Maybe<(string Assignee, string Assigner, string Type)> ReadAssignment(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var e = json.RootElement;
            return (Text(e, "assignee"), Text(e, "assigner"), Text(e, "type"));
        }
        catch (JsonException)
        {
            return Maybe<(string, string, string)>.None;
        }
    }
}

/// <summary>
/// One thread the inbox sees: an issue or pull request assigned to this login with the label `claude`, or a team intake
/// issue (<see cref="Intake"/>: labelled, no assignee, in a repository of the team intake setting). The author and their
/// association matter for an intake issue, whose author is the one asking (it counts when OWNER, MEMBER or COLLABORATOR).
/// <see cref="UpdatedAt"/> is GitHub's updated_at: any comment, label or assignment moves it.
/// </summary>
public sealed record InboxThread(IssueLink Link, string Title, string Body, string Author, string AuthorAssociation, DateTimeOffset UpdatedAt, bool Intake);

/// <summary>What the inbox does with one thread (<see cref="InboxRules.Decide"/>).</summary>
public abstract record InboxStep
{
    /// <summary>Leave the thread this time, for the reason given.</summary>
    public sealed record Skip(string Why) : InboxStep;

    /// <summary>The thread is on this open task on the receiving side: wake its session with the assignment.</summary>
    public sealed record Wake(Guid TaskId) : InboxStep;

    /// <summary>No task holds the thread: claim it and make a task for it.</summary>
    public sealed record Take : InboxStep;

    /// <summary>
    /// The task that held the thread is closed (at <see cref="ClosedAt"/>) and the thread moved after it closed: a
    /// candidate only. The inbox takes it, as a new task related to the closed one, when its look shows a new question
    /// since the close (<see cref="InboxRules.AskedSince"/>); the new task's comment watch starts from ClosedAt, so that
    /// question reaches its session.
    /// </summary>
    public sealed record TakeAgain(Guid ClosedTaskId, DateTimeOffset ClosedAt) : InboxStep;
}

/// <summary>
/// This PC as the login's main PC (Deskbar task ee1dd4d3): its machine id, and since when it is main (MainPcMark.SetAt).
/// Claims under the login by other machines from before <see cref="Since"/> are left over (<see cref="InboxRules.EarliestClaim"/>).
/// </summary>
public sealed record MainSince(Guid Me, DateTimeOffset Since);
