using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A MERGE SETTLES A "MERGE THIS" QUESTION BY ITSELF (task b7f987b4, 2026-11-25). Petre: "whenever you're not waiting on
// me, like now, it should take away the task from my eyes." Seen on task 7f06274f: its session asked "Merge PR 504", he
// merged it, and the session went on rebasing and rerunning tests for minutes before it ran `task answered`. All that
// time the task sat at the top of the bar as waiting on him, though nothing was.
//
// Most questions a session asks are "merge this pull request", and a session writes the pull request as a link
// ("[Deskbar #504](https://github.com/AppifySheets/Deskbar/pull/504)", the briefing asks for it). So Deskbar reads the
// links out of a waiting task's question, asks GitHub where each pull request stands (PullRequestWatch, through `gh`),
// and settles the question itself once nothing it links is still open. The session's own `task answered` later finds
// the task in progress already and changes nothing, so the two never fight.
//
// WHEN A QUESTION IS SETTLED (Settles): no linked pull request is open any more, AND at least one of them was merged or
// closed at or after the moment the task began waiting (TaskItem.WaitingSince). The second half is what keeps a question
// that only MENTIONS a finished pull request ("now that [#500] is in, do you want A or B?") from vanishing the moment it
// is asked: nothing linked closed after the ask, so it waits for Petre as before. A question that only asks for a merge
// also settles on a merge from before the ask (task b7b41050, see Ended): a session can ask for a merge minutes after it
// happened. A link to another task's pull request does not count unless the question only asks for a merge (task
// 41201c83, see ANOTHER TASK'S PULL REQUEST): it was open at the ask, so the timing half lets its merge through.
// Closed without a merge counts too: a
// pull request someone closed is no longer something Petre can merge, so the question is moot either way, and the thread
// line says which it was. A pull request GitHub cannot tell about (gh missing, offline, no access) blocks the settling:
// unknown is never read as closed.
//
// Only GitHub pull request links count, the form `https://github.com/<owner>/<repo>/pull/<n>` (anything after the
// number, "/files" or "#issuecomment-1", is ignored). A bare "#504" names no repository and is left alone.
public static class AskedPullRequests
{
    // owner and repo as GitHub allows them (letters, digits, '-', '_' and '.'), then the number. A trailing path or
    // fragment is not part of the match, so ".../pull/504/files" and ".../pull/504" are one pull request.
    static readonly Regex Link = new(@"https?://github\.com/(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)/pull/(?<number>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The GitHub pull requests a text links to, each once, in the order they first appear. Owner and repo are compared
    /// without case (GitHub's are case-insensitive), so two spellings of one link are one pull request.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> In(string? text) =>
        Link.Matches(text ?? "")
            .Select(m => int.TryParse(m.Groups["number"].Value, out var number)
                ? new PullRequestLink(m.Groups["owner"].Value, m.Groups["repo"].Value, number)
                : null)
            .OfType<PullRequestLink>()
            .DistinctBy(link => link.Key)
            .ToArray();

    // A QUESTION THAT ONLY ASKS FOR A MERGE (task b99e5596, 2026-11-28, the owner: "new chip for PR ready, not a question
    // mark"). Most questions are "merge this pull request", and they wore the same "?" bubble as a real decision, so the
    // two could not be told apart on the bar. Such a question now gets a mark of its own (InboxMark.ReadyToMerge, a merge
    // glyph; the mockup's option A). It counts as one when:
    //   * its opening says merge: the text before its first link or URL starts with "merge", or has "and merge" within its
    //     first few words ("Merge [Deskbar #707](...)", "Review and merge [PR 24](...)", "Mark it ready and merge ..."). The
    //     briefing tells a session to put what the user must do in the first words, so the opening is where the ask is;
    //   * it links at least one GitHub pull request (In), the thing to merge;
    //   * it offers no answer buttons, and is not a deploy hand-over (TaskItem.AwaitsDeploy): those ask for something else.
    //   * it has no "?" outside its links: a question mark means it asks something besides the merge (Url, below).
    // So "Answer in the session: ... Then merge PR 583" keeps the "?" (a decision comes first), as do "Decide whether we
    // should merge the two pages" and "Redeploy ...: [stacks 311] is merged". No GitHub call is needed: once the pull
    // request merges, Settlements settles the question by itself, and the mark goes with it.
    static readonly Regex MergeOpening = new(@"^\W*(?:merge\b|(?:[\w'-]+\s+){1,3}and\s+merge\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Where a question's opening ends: its first markdown link or bare URL.
    static readonly Regex FirstLink = new(@"\[|https?://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A question mark anywhere in the text, links aside (a URL may carry a query string): the question asks something
    // besides the merge ("Merge conflicts on [#12]: keep mine or theirs?", "Should I squash and merge [#12]?", "Merge or
    // close [#12]?"), so it keeps the "?" bubble. Review finding: each of those opened with merge and linked a pull request.
    static readonly Regex Url = new(@"https?://[^\s)\]>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a question's text only asks for a merge (see above): its opening says merge, it links a pull request, and it
    /// asks nothing else (no "?" outside its links).
    /// </summary>
    public static bool AsksMerge(string? question) =>
        In(question).Count > 0 && MergeOpening.IsMatch(Opening(question!)) && !AsksSomethingElse(question!);

    /// <summary>
    /// Whether the text has a question mark outside its links (a URL may carry a query string): it asks something, a
    /// decision or a reply, and not only for an action the user takes. Also read by RunningQuestions (task fa22a198).
    /// </summary>
    public static bool AsksSomethingElse(string text) => Url.Replace(text, "").Contains('?');

    /// <summary>Whether a task waits on the user only for a merge (see above): the task's open question, with no answer buttons.</summary>
    public static bool AsksMerge(TaskItem task) =>
        task.Status == TaskStatus.WaitingOnYou && !task.AwaitsDeploy && task.QuestionOptions.Count == 0
        && task.Question.Map(AsksMerge).GetValueOrDefault(false);

    // The question's text before its first link: the words that say what is asked.
    static string Opening(string question) =>
        FirstLink.Match(question) is { Success: true } link ? question[..link.Index] : question;

    /// <summary>
    /// The open tasks waiting on Petre whose question links at least one pull request, with those links: what the watch
    /// asks GitHub about. A snoozed task counts too, since it still waits and settling it is still right.
    /// A question that links one of the task's own DEPLOY pull requests is left out altogether (task 1565789d,
    /// TaskItem.DeployPullRequests): it goes on to ask for the deploy that follows that merge ("merge stacks #309, then
    /// press Pull and redeploy"), so no merge may settle it and take the redeploy off Petre's list. RepoWatch tells the
    /// session of the deploy merge instead, and the session answers the question once the new version runs. The whole
    /// question, not just the deploy link (review finding): with the link filtered out, "merge #579 and stacks #309, then
    /// redeploy" settled on #579's merge alone while #309 and the redeploy still waited on him.
    /// Another task's pull request, only mentioned, is left out of the links (task 41201c83, see ANOTHER TASK'S PULL
    /// REQUEST below), and a question left with no links is not watched.
    /// </summary>
    public static IReadOnlyList<(TaskItem Task, IReadOnlyList<PullRequestLink> Links)> Watched(TaskBoard board) =>
        board.Tasks
            .Where(t => t.IsOpen && t.Status == TaskStatus.WaitingOnYou && t.Question.HasValue)
            .Select(t => (Task: t, Links: In(t.Question.Value)))
            .Where(x => x.Links.All(l => x.Task.DeployPullRequests.All(d => d.Key != l.Key)))
            .Select(x => (x.Task, Links: Settling(board, x.Task, x.Links)))
            .Where(x => x.Links.Count > 0)
            .ToArray();

    // ANOTHER TASK'S PULL REQUEST (task 41201c83, 2026-12-05). Seen on 2026-11-30 on task d471559f: its session asked
    // "Decide whether rebase nudges should skip the usage pace ... For [Deskbar #814] the trace shows ...", with "Do it" and
    // "Leave it" to choose from. #814 was task 2d3ccb8d's pull request, used here only as the example; it merged three
    // minutes later, and Deskbar settled the decision, which nobody had made. The timing half of the rule (a link must end
    // after the ask) could not catch it, because #814 was still open when the question was asked.
    //
    // So a link that another task records as its pull request (TaskItem.PullRequests or DeployPullRequests), and this task
    // does not, is that task's work: this question only mentions it, and its merge says nothing about this question. Such
    // links are dropped before the rule looks at them. If none are left, the question is not watched and waits for Petre
    // as before. If some are left, only they count, so the other task's still open pull request does not hold up a
    // question about this task's own one.
    //
    // A question that only asks for a merge (AsksMerge) keeps every link: "Merge [#600] so I can rebase on it" asks Petre
    // for exactly that other task's merge, so the merge answers it (the case TaskService.SettleQuestion's OthersOwn was
    // written for, which then leaves the link off this task's record).
    static IReadOnlyList<PullRequestLink> Settling(TaskBoard board, TaskItem task, IReadOnlyList<PullRequestLink> links) =>
        AsksMerge(task) ? links : links.Where(link => !OthersOwn(board, task, link)).ToArray();

    // Whether another task records the pull request as its own, and this one does not.
    static bool OthersOwn(TaskBoard board, TaskItem task, PullRequestLink link) =>
        !Records(task, link) && board.Tasks.Any(t => t.Id != task.Id && Records(t, link));

    static bool Records(TaskItem task, PullRequestLink link) =>
        task.PullRequests.Concat(task.DeployPullRequests).Any(p => p.Key == link.Key);

    // A MERGE ASKED FOR AFTER THE MERGE (task b7b41050, 2026-12-04, the owner: "wrong status. it's merged"). Seen on task
    // fc4c01dd: Deskbar #912 merged at 07:29, while its session still waited for CI to report, and at 07:32 the session asked
    // "Merge [Deskbar #912](...)". Nothing linked ended after the ask, so the timing half kept the question open, and the
    // task sat under "Waits for your merge" for hours over a pull request that was already in. The timing half is there for
    // questions that only MENTION a finished pull request, and those ask something ("now that [#500] is in, A or B?"). A
    // question that only asks for a merge (AsksMerge: it opens with merge, links a pull request, has no "?", no answer
    // buttons, no deploy hand-over) cannot be that. So when nothing it links ended after the ask, its links that MERGED
    // before the ask stand in: that merge is the work the question asked for. Only merges: a merge-only question whose links
    // were all closed WITHOUT a merge before the ask still waits (review finding), since settling it would tell nobody and
    // take a broken hand-over off the user's list. And only as a fallback (review finding): when something linked did end
    // after the ask, the old rule picks the links, so "merge [#505], stacked on [#504], merged yesterday" neither records
    // nor tells #504.

    /// <summary>
    /// The links of a question whose ending settles it, and so the ones its session hears about and its task records
    /// (Settlement.Ended): the links merged or closed at or after <paramref name="waitingSince"/>; when there are none and
    /// <paramref name="asksMerge"/>, the links merged before it (see above). Empty while any link is unknown or still open:
    /// <paramref name="facts"/> holds what was learned, keyed by <see cref="PullRequestLink.Key"/>, and unknown settles nothing.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> Ended(IReadOnlyList<PullRequestLink> links, IReadOnlyDictionary<string, PullRequestFacts> facts,
        DateTimeOffset waitingSince, bool asksMerge = false)
    {
        if (!links.All(link => facts.TryGetValue(link.Key, out var f) && f.State != PullRequestState.Open))
            return [];
        var since = links.Where(link => facts[link.Key].ClosedAt.Map(at => at >= waitingSince).GetValueOrDefault(false)).ToArray();
        return since.Length > 0 || !asksMerge
            ? since
            : links.Where(link => facts[link.Key].State == PullRequestState.Merged).ToArray();
    }

    /// <summary>
    /// Whether the question is settled by what GitHub says (see the header): every link known, none open, and at least
    /// one ended in a way that settles it (<see cref="Ended"/>): merged or closed at or after <paramref name="waitingSince"/>,
    /// or, for a question that only asks for a merge (<paramref name="asksMerge"/>), merged at any time.
    /// </summary>
    public static bool Settles(IReadOnlyList<PullRequestLink> links, IReadOnlyDictionary<string, PullRequestFacts> facts, DateTimeOffset waitingSince,
        bool asksMerge = false) =>
        links.Count > 0 && Ended(links, facts, waitingSince, asksMerge).Count > 0;

    /// <summary>
    /// The questions to settle now, from the board and what GitHub said: for each, the task, the question as it was read
    /// (so a new ask that lands meanwhile is not the one settled, see TaskBoard.SettleQuestion) and the thread line that
    /// says why.
    /// </summary>
    public static IReadOnlyList<Settlement> Settlements(TaskBoard board, IReadOnlyDictionary<string, PullRequestFacts> facts, DateTimeOffset now) =>
        Watched(board)
            // The links whose ending settles each question (Ended). The task's AsksMerge, not the text's (task b7b41050): a
            // deploy hand-over ("merge it, then redeploy") or a question with answer buttons asks more than the merge, so it
            // keeps the timing rule. In "now that [#500] is in, merge [#501]" the long-merged #500 is neither news to the
            // session nor this task's work, and Ended leaves it out.
            .Select(x => (x.Task, x.Links, Ended: Ended(x.Links, facts, x.Task.WaitingSince.GetValueOrDefault(x.Task.Raised), AsksMerge(x.Task))))
            .Where(x => x.Ended.Count > 0)
            .Select(x => new Settlement(x.Task.Id, x.Task.Question.Value, Note(x.Links, facts),
                x.Ended.Select(link => (link, facts[link.Key].State)).ToArray()))
            .ToArray();

    // A SETTLED QUESTION WAKES ITS SESSION (task ede8dbe8, 2026-11-27). Seen on a colleague's task: the session asked for a
    // stock pull request to be marked ready, it merged, this watch settled the question, and the session sat idle for
    // seven minutes until the manager commented, though it had the deploy check and `task done` still to do. Settling only
    // wrote a thread line, and Deskbar's minute poll (RepoWatch), which does wake a session on a merge, watches only the
    // pull requests recorded on the task, which this one was not. TaskService.SettleQuestion now sends this text through
    // the watch's nudges for every link the minute poll does not cover itself.

    /// <summary>
    /// What the session hears when its question was settled by what happened to <paramref name="ended"/>, each link with
    /// its final state: a merge asks it to check the merge commit's runs itself (nothing follows them for a pull request
    /// the minute poll did not watch) and carry on in the briefing's order; a close without a merge asks it to see why.
    /// </summary>
    // Each link's news, then the instruction for merges once, however many merged.
    public static string WakeText(IReadOnlyList<(PullRequestLink Link, PullRequestState State)> ended) =>
        "Your question is settled: "
        + string.Join("; ", ended.Select(e => e.State == PullRequestState.Merged
            ? $"{e.Link.Label} ({e.Link.Url}) merged"
            : $"{e.Link.Label} ({e.Link.Url}) was closed without merging, so find out why and carry on, or ask the user"))
        + "."
        + (ended.Any(e => e.State == PullRequestState.Merged)
            ? " Deskbar did not follow the runs on the merge commit, so check them, then carry on in the briefing's order: released, deployed, done."
            : "");

    /// <summary>
    /// Deskbar's line in the thread when it settles a question: "Question settled: [Deskbar #504](...) was merged."
    /// Several links are joined with commas and "and", each with what happened to it. No author or time in the text: the
    /// thread's header shows both (task aa42794f, "too much bla bla").
    /// </summary>
    public static string Note(IReadOnlyList<PullRequestLink> links, IReadOnlyDictionary<string, PullRequestFacts> facts)
    {
        var parts = links.Select(link => $"[{link.Label}]({link.Url}) was {(facts[link.Key].State == PullRequestState.Merged ? "merged" : "closed without merging")}").ToArray();
        var joined = parts.Length == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " and " + parts[^1];
        return $"Question settled: {joined}.";
    }

    /// <summary>
    /// The REST path of one pull request, <c>repos/o/r/pulls/n</c>, which <c>gh api</c> asks with <see cref="RestJq"/>.
    /// </summary>
    public static string RestPath(PullRequestLink link) => $"repos/{link.Owner}/{link.Repo}/pulls/{link.Number}";

    /// <summary>
    /// The jq that turns GitHub's REST answer for a pull request (<see cref="RestPath"/>) into what `gh pr view --json
    /// state,closedAt,mergeCommit` prints, so <see cref="Parse"/> and RunningChanges.ParseMerge read either.
    /// </summary>
    // WHY REST AND NOT `gh pr view` (task 5edf0e00, measured 2026-12-06 21:02Z). `gh pr view` asks GitHub's GraphQL API,
    // and on Petre's machine, with a dozen sessions polling their pull requests, every GraphQL pull request query was
    // refused for minutes on end ("API rate limit already exceeded for user ID ...", even while the rateLimit query itself
    // still answered), while `gh api repos/o/r/pulls/n` answered in a second. A refused look keeps the last answer, so a
    // pull request merged in that time stayed "open" under Deskbar's chips. The two APIs draw on separate budgets.
    // REST's state is only "open" or "closed", with `merged` saying which kind of closed. Its merge_commit_sha is set on
    // an OPEN pull request too (GitHub's test merge), so it is passed on only when merged, as gh's mergeCommit is.
    // Measured to print the same JSON as `gh pr view` for a merged, an open and a closed-unmerged pull request (Deskbar
    // #987, #992 and #823). `body` rides along for FixLinks (Deskbar task 29187cc1): the tasks a merged pull request
    // says it fixes are read from the answer the watch already gets, so the link costs no call of its own. Parse and
    // ParseMerge ignore it.
    public const string RestJq =
        """{state: (if .merged then "MERGED" elif .state == "open" then "OPEN" else "CLOSED" end), closedAt: .closed_at, mergeCommit: (if .merged then {oid: .merge_commit_sha} else null end), body: .body}""";

    /// <summary>
    /// What `gh pr view &lt;url&gt; --json state,closedAt` printed, read: the state and when it closed. Measured on
    /// 2026-11-25: <c>{"closedAt":"2026-11-25T07:06:18Z","state":"MERGED"}</c>, and an open one has <c>"closedAt":null</c>.
    /// Anything else is a failure, never a guess.
    /// </summary>
    public static Result<PullRequestFacts> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String)
                return Result.Failure<PullRequestFacts>($"gh gave no state: {json}");
            var parsed = state.GetString()!.ToUpperInvariant() switch
            {
                "OPEN" => Maybe.From(PullRequestState.Open),
                "MERGED" => Maybe.From(PullRequestState.Merged),
                "CLOSED" => Maybe.From(PullRequestState.Closed),
                _ => Maybe<PullRequestState>.None,
            };
            var closedAt = root.TryGetProperty("closedAt", out var closed) && closed.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(closed.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? Maybe.From(at)
                : Maybe<DateTimeOffset>.None;
            return parsed.HasValue
                ? new PullRequestFacts(parsed.Value, closedAt)
                : Result.Failure<PullRequestFacts>($"gh gave an unknown state: {state.GetString()}");
        }
        catch (JsonException e)
        {
            return Result.Failure<PullRequestFacts>($"gh's answer is not JSON: {e.Message}");
        }
    }
}

/// <summary>
/// A GitHub pull request a question links to. <see cref="Key"/> is the lower-cased "owner/repo#n" that two spellings of
/// one link share; <see cref="Label"/> is how the thread line names it, "Deskbar #504", as a session writes it.
/// </summary>
public sealed record PullRequestLink(string Owner, string Repo, int Number)
{
    public string Key => $"{Owner}/{Repo}#{Number}".ToLowerInvariant();

    public string Url => $"https://github.com/{Owner}/{Repo}/pull/{Number}";

    public string Label => $"{Repo} #{Number}";
}

/// <summary>Where a pull request stands on GitHub.</summary>
public enum PullRequestState { Open, Merged, Closed }

/// <summary>What GitHub says about one pull request: its state, and when it was merged or closed (none while open).</summary>
public sealed record PullRequestFacts(PullRequestState State, Maybe<DateTimeOffset> ClosedAt);

/// <summary>
/// A question to settle: the task, the question as it was read, Deskbar's line for the thread, and every pull request the
/// question links with the state that settled it (merged or closed), so the session can be told and the merged ones recorded.
/// </summary>
public sealed record Settlement(Guid TaskId, string Question, string Note, IReadOnlyList<(PullRequestLink Link, PullRequestState State)> Ended);
