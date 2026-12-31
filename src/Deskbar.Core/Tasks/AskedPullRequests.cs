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
// happened. Unless the question only asks for a merge, a link counts only if the task records it as its own pull
// request and the question asks no decision (task 41201c83 and Deskbar-reports #28, #53, #55, see ANOTHER TASK'S PULL
// REQUEST): a link only mentioned may well be open at the ask, so the timing half alone lets its merge through.
// Closed without a merge counts too: a
// pull request someone closed is no longer something Petre can merge, so the question is moot either way, and the thread
// line says which it was. A pull request GitHub cannot tell about (gh missing, offline, no access) blocks the settling:
// unknown is never read as closed.
//
// A question that only waits for a merge the user CANNOT make (GitHub gives them no push access there) is settled too,
// while its pull requests are still open, and without waking its session (task 4d890f8c, see A MERGE THE USER CANNOT
// MAKE IS TAKEN BACK below).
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
    /// Unless the question only asks for a merge, a link counts only when this task records it as its own and the
    /// question asks no decision (Deskbar-reports #28, #53, #55; see A PULL REQUEST NO TASK RECORDS below), and a
    /// question left with no links is not watched.
    /// </summary>
    public static IReadOnlyList<(TaskItem Task, IReadOnlyList<PullRequestLink> Links)> Watched(TaskBoard board) =>
        board.Tasks
            .Where(t => t.IsOpen && t.Status == TaskStatus.WaitingOnYou && t.Question.HasValue)
            .Select(t => (Task: t, Links: In(t.Question.Value)))
            .Where(x => x.Links.All(l => x.Task.DeployPullRequests.All(d => d.Key != l.Key)))
            .Select(x => (x.Task, Links: Settling(x.Task, x.Links)))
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
    // written for).
    //
    // A PULL REQUEST NO TASK RECORDS, AND A QUESTION THAT ASKS FOR DECISIONS (Deskbar-reports #28, #53 and #55, 2026-12-12).
    // The rule above still let two kinds of mention settle a question:
    //   * a link no task records at all. Report #53: a design question on task a0014b69 ("Tell me whether ... runs
    //     Deskbar ... What's your question for her session?") quoted a colleague's gepha-geo/stock #724 as background; it
    //     merged, Deskbar settled the question and then, having recorded #724, offered to move the task to that
    //     repository's workspace. Report #55: a three-way choice on task c139c990 linked a rules pull request only to name
    //     the rule it cited (personalized-health #845), and its merge settled a choice nobody had made;
    //   * the task's OWN pull request in a question that also asks for decisions. Report #28: task debee034 asked "Merge
    //     [Deskbar PR 901] once CI is green ... Three more need you ... Yes or no?", and #901's merge settled the decisions
    //     with it. (Its second ask, settled by the running build, is RunningQuestions' half of the same reports.)
    // So a link now counts only in one of two cases. The question only asks for a merge (AsksMerge): every link, whoever's
    // it is, as above. Otherwise only the links this task records as its own pull requests (TaskItem.PullRequests or
    // DeployPullRequests), and only while the question asks nothing besides (no answer buttons, no "?" outside its links):
    // a "?" or a set of buttons is a decision, and no merge makes it. Nothing is lost by leaving such a question waiting:
    // RepoWatch's minute poll wakes the session when its own pull request merges, and the session settles or re-asks.
    // The board is no longer needed for this, so the old "another task records it" check went with it: another task's
    // pull request is one this task does not record, so it was always the subset this rule leaves out.
    static IReadOnlyList<PullRequestLink> Settling(TaskItem task, IReadOnlyList<PullRequestLink> links) =>
        AsksMerge(task) ? links
        : AsksOnlyForWork(task) ? links.Where(link => Records(task, link)).ToArray()
        : [];

    // Whether the task's question asks for no decision: no answer buttons and no "?" outside its links.
    static bool AsksOnlyForWork(TaskItem task) =>
        task.QuestionOptions.Count == 0 && !AsksSomethingElse(task.Question.Value);

    /// <summary>Whether the task records the pull request as its own, as work or as its deploy.</summary>
    public static bool Records(TaskItem task, PullRequestLink link) =>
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
    // after the ask, the old rule picks the links, so "merge [#505], stacked on [#504], merged yesterday" does not
    // tell #504.

    /// <summary>
    /// The links of a question whose ending settles it, and so the ones its session hears about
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

    // A MERGE THE USER CANNOT MAKE IS TAKEN BACK (task 4d890f8c; the fact and the reasons are in MergePermissions). A user,
    // 2026-12-08: a task whose session asked "Wait for the owner to merge [#18](...), or tell him it is there. Nothing else
    // is needed from you." read "Waits for your answer", in a repository where GitHub gives the user no push access. Such
    // a question is not one for the user (WaitsOnOthersMerge) when all of these hold:
    //   * it links at least one GitHub pull request, every one is one of the task's OWN recorded pull requests
    //     (TaskItem.PullRequests), known open, and in a repository where the user is known not to be able to merge. Own
    //     ones only: HasOpenPullRequest reads only those, so only then does the task show
    //     "Waits for merge" once taken back, the stall rule leave it alone (MergePermissions.Awaits) and RepoWatch wake its
    //     session at the merge. A linked pull request of another task's would leave it idle and asked again in 15 minutes;
    //   * it asks nothing else: no "?" outside its links (AsksSomethingElse), no answer buttons, not a deploy hand-over;
    //   * its opening (the text before its first link) is about the merge and never speaks to the user: it opens with the
    //     bare word merge (OnlyMerge: "Merge ..."), or with wait, waits or waiting and names the merge in that opening
    //     ("Wait for the owner to merge", "Waiting for the merge of"). Any "you" or "your" in the opening (YouWord)
    //     asks them for something and stays a question ("Wait for your OK to merge", "Merge your branch first, then"),
    //     and so does a "X and merge" opening ("Review and merge", "Try the build and merge"): it asks the user to do X,
    //     which needs no merge right (review finding). MergeOpening itself is wider on purpose, it drives the other mark.
    // A KNOWN LIMIT, shared with AsksMerge: a merge-only ask that also offers something else without a "?" ("Merge [#18],
    // or say 'staging'") is taken back like any merge-only ask when the user cannot merge. Not solved here on purpose.
    // Deskbar settles it (PullRequestWatch, through TaskService.SettleQuestion, as a merge settles a "merge this" question)
    // with a Settlement whose Ended is empty: the task goes back to In progress and to Claude with OthersMergeNote in its
    // thread, nothing is recorded as ended, and its session is NOT woken: it has nothing to do until the merge, which
    // RepoWatch tells it. Known before the ask, the question is never raised (`task ask` answers with NotAskedText).
    // Unknown facts take nothing back: the question waits for the user, as before.
    static readonly Regex WaitOpening = new(@"^\W*wait(?:s|ing)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The merge named in a wait's opening.
    static readonly Regex MergeWord = new(@"\bmerg(?:e|ed|es|ing)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // An opening that starts with the bare word merge, without MergeOpening's "X and merge" form.
    static readonly Regex OnlyMerge = new(@"^\W*merge\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "you", "your" or "yours" in the opening: it speaks to the user, so it asks them for something. The report
    // behind this rule named the owner in its opening; its "you" came after the link ("Nothing else is needed from you").
    static readonly Regex YouWord = new(@"\byou(?:rs?)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a question is not one for the user because it only waits for merges the user cannot make (see above):
    /// <paramref name="options"/> answer buttons and <paramref name="deploy"/> (a hand-over) rule it out; every link must be
    /// in <paramref name="own"/>, known open by <paramref name="stateOf"/>, and in a repository <paramref name="canMerge"/>
    /// knows the user cannot merge in.
    /// </summary>
    public static bool WaitsOnOthersMerge(string question, int options, bool deploy, IReadOnlyList<PullRequestLink> own,
        Func<PullRequestLink, Maybe<PullRequestState>> stateOf, Func<PullRequestLink, Maybe<bool>> canMerge)
    {
        var links = In(question);
        var opening = Opening(question);
        return options == 0 && !deploy && links.Count > 0
            && links.All(link => own.Any(o => o.Key == link.Key)
                && stateOf(link) is { HasValue: true, Value: PullRequestState.Open }
                && MergePermissions.CannotMerge(link, canMerge))
            && !AsksSomethingElse(question)
            && !YouWord.IsMatch(opening)
            && (OnlyMerge.IsMatch(opening) || (WaitOpening.IsMatch(opening) && MergeWord.IsMatch(opening)));
    }

    // A question that was set aside and came back (TaskBoard.Restored, through `task ask --again` or Deskbar's own restore)
    // is never taken back: it lost its answer buttons on the way (TaskItem.QuestionOptions), so Deskbar cannot know it was
    // not a choice. A fresh ask sets Raised and WaitingSince together; Restored moves Raised and keeps WaitingSince.
    static bool CameBack(TaskItem task) => task.WaitingSince.HasValue && task.Raised > task.WaitingSince.Value;

    /// <summary>Whether a waiting task's open question only waits for merges the user cannot make (WaitsOnOthersMerge).</summary>
    public static bool WaitsOnOthersMerge(TaskItem task, Func<PullRequestLink, Maybe<PullRequestState>> stateOf, Func<PullRequestLink, Maybe<bool>> canMerge) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && !CameBack(task)
        && WaitsOnOthersMerge(task.Question.Value, task.QuestionOptions.Count, task.AwaitsDeploy, task.PullRequests, stateOf, canMerge);

    /// <summary>
    /// The questions to take back now because they only wait for merges the user cannot make (see above), from the board,
    /// what GitHub said about the pull requests (<paramref name="facts"/>, keyed by <see cref="PullRequestLink.Key"/>) and
    /// the repositories' permissions (<paramref name="canMerge"/>, TaskService.CanMerge). Each Settlement's Ended is empty.
    /// </summary>
    public static IReadOnlyList<Settlement> OthersMerge(TaskBoard board, IReadOnlyDictionary<string, PullRequestFacts> facts, Func<PullRequestLink, Maybe<bool>> canMerge) =>
        Watched(board)
            .Select(x => x.Task)
            .Where(task => WaitsOnOthersMerge(task,
                link => facts.TryGetValue(link.Key, out var f) ? f.State : Maybe<PullRequestState>.None, canMerge))
            .Select(task => new Settlement(task.Id, task.Question.Value, OthersMergeNote(In(task.Question.Value)), []))
            .ToArray();

    /// <summary>
    /// Deskbar's line in the thread when it takes such a question back: "Not a question for you: GitHub says you cannot
    /// merge [Deskbar #18](...). The task waits for its merge." Several links are joined as <see cref="Note"/> joins them.
    /// </summary>
    public static string OthersMergeNote(IReadOnlyList<PullRequestLink> links) =>
        $"Not a question for you: GitHub says you cannot merge {Joined(links.Select(link => $"[{link.Label}]({link.Url})").ToArray())}. The task waits for its {(links.Count == 1 ? "merge" : "merges")}.";

    /// <summary>
    /// What `task ask` answers a session whose question was not raised because it only waits for merges the user cannot
    /// make (see above): why, and what to do instead.
    /// </summary>
    public static string NotAskedText(IReadOnlyList<PullRequestLink> links) =>
        $"Not asked: GitHub says the user cannot merge {Joined(links.Select(link => link.Label).ToArray())}, so it is not theirs to do. "
        + "Say what it waits on in your status line and end your turn; Deskbar shows the task as waiting for merge and wakes you when it merges.";

    // "a", "a and b", "a, b and c".
    static string Joined(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];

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
    /// <paramref name="unrecorded"/> are the merges no task records: the session is told to put its own work on the task and
    /// to leave alone what it only listed for the user (Deskbar-reports #217, TaskService.SettleQuestion).
    /// <paramref name="others"/> are another task's work: their runs, deploy or close are that task's session's to handle.
    /// </summary>
    // Each link's news, then the instruction for merges once, however many merged. The unrecorded ones come before it,
    // since for a pull request that was only listed there are no runs to check and nothing to deploy.
    public static string WakeText(IReadOnlyList<(PullRequestLink Link, PullRequestState State)> ended, IReadOnlyList<PullRequestLink> unrecorded,
        IReadOnlyList<PullRequestLink> others) =>
        "Your question is settled: "
        + string.Join("; ", ended.Select(e => e.State == PullRequestState.Merged
            ? $"{e.Link.Label} ({e.Link.Url}) merged"
            : $"{e.Link.Label} ({e.Link.Url}) was closed without merging" + (others.Contains(e.Link) ? "" : ", so find out why and carry on, or ask the user")))
        + "."
        + (ended.Select(e => e.Link).Where(others.Contains).ToArray() is { Length: > 0 } theirs
            ? $" {Joined(theirs.Select(l => l.Label).ToArray())} {(theirs.Length == 1 ? "is" : "are")} another task's work, and its session sees to the runs and the deploy: "
              + "carry on with whatever of yours waited for it, and nothing else."
            : "")
        + (unrecorded.Count > 0
            ? $" No task records {Joined(unrecorded.Select(l => l.Label).ToArray())}. Put each one that is this task's own work on it with "
              + "deskbar.cmd task pr <url> --session <your session id>, or its deploy cannot be reported; "
              + "add --deploy for one you did not open whose merge comes before your deploy. "
              + "One you only listed for the user is not yours: do not record it, and skip what follows for it."
            : "")
        + (ended.Any(e => e.State == PullRequestState.Merged && !others.Contains(e.Link))
            ? " Deskbar did not follow the runs on the merge commit, so check them, then carry on in the briefing's order: released, deployed, done."
              // Its base is not known here (Deskbar-reports #179, RepoWatch.Stacked.cs has the rule for the merges the watch sees).
              + " One merged into another branch than the repository's default has not shipped: it ships with the pull request that takes that branch there, so wait for that one."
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
    // says it fixes are read from the answer the watch already gets, so the link costs no call of its own. `base` and
    // `defaultBranch` ride along for StackedMerges (Deskbar task c8383208): a pull request merged into another feature
    // branch runs when the one that carried that branch runs, not when its own merge commit does. Parse and
    // ParseMerge ignore it.
    public const string RestJq =
        """{state: (if .merged then "MERGED" elif .state == "open" then "OPEN" else "CLOSED" end), closedAt: .closed_at, mergeCommit: (if .merged then {oid: .merge_commit_sha} else null end), body: .body, base: .base.ref, defaultBranch: .base.repo.default_branch}""";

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
/// one link share; <see cref="Label"/> is how Deskbar names it, "Deskbar PR #504" (GitHubNames).
/// </summary>
public sealed record PullRequestLink(string Owner, string Repo, int Number)
{
    public string Key => $"{Owner}/{Repo}#{Number}".ToLowerInvariant();

    public string Url => $"https://github.com/{Owner}/{Repo}/pull/{Number}";

    public string Label => GitHubNames.Name(Repo, IssueKind.PullRequest, Number);

    /// <summary>The lower-cased "owner/repo" its repository's facts are kept by (MergePermissions, task 4d890f8c).</summary>
    public string Repository => $"{Owner}/{Repo}".ToLowerInvariant();
}

/// <summary>Where a pull request stands on GitHub.</summary>
public enum PullRequestState { Open, Merged, Closed }

/// <summary>What GitHub says about one pull request: its state, and when it was merged or closed (none while open).</summary>
public sealed record PullRequestFacts(PullRequestState State, Maybe<DateTimeOffset> ClosedAt);

/// <summary>
/// A question to settle: the task, the question as it was read, Deskbar's line for the thread, and every pull request the
/// question links with the state that settled it (merged or closed), so the session can be told.
/// Empty for a question taken back because the user cannot make the merge it asks for (AskedPullRequests.OthersMerge, task
/// 4d890f8c): nothing ended, so the session is not woken.
/// </summary>
public sealed record Settlement(Guid TaskId, string Question, string Note, IReadOnlyList<(PullRequestLink Link, PullRequestState State)> Ended);
