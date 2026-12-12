using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE RUNNING BUILD SETTLES AN "UPDATE DESKBAR" QUESTION BY ITSELF (task fa22a198, 2026-11-28). The user, seeing three
// tasks still ask "Update Deskbar to v2.6.77" while his Deskbar already ran 2.6.77: "why didn't tasks show as done?", and
// of their sessions, "wouldn't they know by themselves?".
//
// WHAT HAPPENED. Three Deskbar tasks merged, v2.6.77 was released at 01:41 his time, and at 01:45 each session asked him to
// update and went idle. He installed 2.6.77 at 09:23 (the PC slept in between). Within a minute the running-change watch
// (RunningChangeWatch) saw that the running commit contains the three pull requests and filled their ticks, but that
// answer only redrew the views (TaskService.Arrived): it settled no question and told no session. The deploy wake
// (DeployWaits, task 6a4104c0) skips Deskbar's own pull requests on purpose, since the running build decides those and a
// report never does (DeployNotices' selfChecked). So for the one repository where Deskbar knows the answer itself, nothing
// acted on it, and the questions stood until the manager commented by hand.
//
// THE RULE, the way a merge settles a merge question (AskedPullRequests, task b7f987b4) and wakes the session (task
// ede8dbe8). A waiting task's question is settled once the running build carries the task's change, when ALL of these hold:
//   * the task is open, Waiting on you, with a question and no answer buttons (buttons ask for a choice, not an update);
//   * the question asks for the update: it names a version ("v2.6.77", or a releases/tag/v2.6.77 link) and the
//     version it asks for (AskedVersion: the highest it names, leaving out a running build written with its commit)
//     is one this build has reached, or it is a deploy hand-over (`task ask --deploy`) that names none.
//     All three asks seen named v2.6.77, and one was asked without --deploy, so the flag alone would have missed it. A
//     plain instruction that names no version ("Look at the new chip on the bar") is never settled: any restart (a
//     reboot, a crash, a later update) would otherwise read as the install it asked for (review finding). A version
//     named that this build has not reached ("update to v2.6.78" while 2.6.77 runs) waits too. A deploy hand-over
//     must also ask nothing else (no "?" outside its links);
//   * the task records at least one pull request of this build's repository, and its change runs as a whole
//     (RunningChanges.Of says Running: every recorded pull request merged and in this build, or, for another repository,
//     reported deployed). A task that also waits on another app's redeploy is not settled by Deskbar's own version;
//   * every pull request the question links is one the task records (its own work, covered by the line above). A question
//     linking anything else ("merge [#712] next") is about that link and is left to its own watch;
//   * it asks nothing besides the update: no "?" outside its links (Deskbar-reports #28, see A QUESTION THAT ALSO ASKS
//     FOR DECISIONS below);
//   * the task began waiting BEFORE this Deskbar started (runningSince). The update is what restarted it, so a question
//     asked before the start and a change running after it means the update landed after the ask. A question asked
//     while this build already ran the change is about something else (a session should not ask the user to install what
//     he runs), so it is left alone. ONE EXCEPTION, a deploy hand-over that names a version (task 23b1f7de, see below).
//
// THE HAND-OVER THAT RACED THE UPDATE (task 23b1f7de, 2026-12-04). A session read the running version (2.6.157), wrote
// "Install Deskbar v2.6.158 from the tray's update item ... The running app is still 2.6.157" and asked it with --deploy.
// Between its read and its ask Deskbar updated itself: 2.6.158 started at 15:25:09 and the ask landed at 15:25:33. The
// question was 24 seconds younger than the build, so the rule above left it alone, and the user, already on 2.6.158,
// had to file a task saying "i'm already on that version". A hand-over marked --deploy that names a version is not
// "about something else": it asks for exactly that install, and the session read the old version just before asking. So
// such a question is settled whenever it was asked, as long as the version it names is the one this build runs. The
// age rule still guards every unmarked question and every hand-over that names no version ("redeploy the site", asked by
// a task that also records a Deskbar pull request, is not answered by Deskbar's own version).
//
// A QUESTION THAT ALSO ASKS FOR DECISIONS (Deskbar-reports #28, 2026-12-12). Task debee034 asked "Close the nine fixed
// reports, then answer two decisions. All the fixes run in your 2.6.149 ... build it, yes or no? ... a mockup first, yes
// or no?". It named a version only to say the fixes were already running, its task recorded two Deskbar pull requests,
// and it linked no pull request, so every line of the rule held once 2.6.150 started: Deskbar settled it and told the
// session not to ask again, and the closing and both decisions were dropped. The deploy hand-over already had to ask
// nothing else; now every question does. One with a "?" outside its links asks for an answer, not an install, so the
// running build leaves it waiting, and the deploy wake (DeployWaits) or the session itself takes it from there.
//
// WHAT FOLLOWS (TaskService.SettleRunning): the question is settled with a line in the thread naming the version and the
// pull requests, and the session is woken through the watch's nudges to report the deploy and finish (deployed, done). Its
// own `task answered` then finds the task in progress and changes nothing.
//
// WHEN IT IS ASKED: each time GitHub's answers change (TaskService.Arrived), which at a start is within a minute or two,
// and each time a question is asked (TaskService.Ask, task 23b1f7de): GitHub's answers about this build are usually all in
// within seconds of a start, so a hand-over asked after them would otherwise wait for an answer that never changes.
// A task that also records another app's pull request is settled only by an answer that lands after that app's deploy
// report; until then that pull request keeps it on DeployWaits' schedule (it is not this build's), so its session is
// woken to check either way.
//
// A PURE FUNCTION: the board, the running build, GitHub's answers and when this Deskbar started come in.
public static class RunningQuestions
{
    // A version as a session writes it: "v2.6.77", "2.6.77" or the tag in a releases/tag/v2.6.77 link. Not the middle of
    // a longer dotted number (an address, a four-part version), and a sentence's closing full stop is not part of it.
    static readonly Regex VersionToken = new(@"(?<![\w.])v?(?<v>\d+\.\d+\.\d+)(?!\.?\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A commit written after a version: "+6b7d601" in "2.6.441+6b7d601". Six hex characters at least and then no more
    // letters or digits, so "2.6.86+dev" or "+fix" is not read as one.
    static readonly Regex CommitSuffix = new(@"\G\+[0-9a-f]{6,40}(?![0-9a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // THE VERSION ASKED FOR, NOT A RUNNING BUILD THE QUESTION MENTIONS (task f1ebd415, 2026-12-05). A hand-over often names
    // two versions: the release to install and the build running now. On 11-28 task 71aae045 asked "Install [v2.6.86]
    // (.../releases/tag/v2.6.86) ... The Deskbar running now is a test build from the recent-workspaces-picker worktree
    // (2.6.441+6b7d601)". The highest version named was the test build's 2.6.441, which no release had reached a week
    // later (the user ran 2.6.170), so the question never settled and the task asked for a deploy long done: "it's
    // deployed, still waiting". A version written as a build, a number plus a commit, is what a session writes to say what
    // runs; nobody is asked to install a commit. So those are left out and the highest of the rest is the version asked
    // for. Still the HIGHEST of the rest, on purpose (review finding): preferring a linked release instead would let an
    // old release linked as context ("broken since [v2.6.50](...), install v2.6.80"), the running version linked ("you
    // run [v2.6.158](...), install 2.6.160", which NamesTheInstall would then match at once) or another project's release
    // settle the question early. A question that names only builds keeps the old reading, the highest of them, so a
    // "try the test build 2.6.441+6b7d601" hand-over waits for that number rather than counting as naming none.
    /// <summary>The version a question asks the user to install (see the comment above), or none.</summary>
    public static Maybe<Version> AskedVersion(string text) =>
        VersionToken.Matches(text).ToArray() is var named
        && Highest(named.Where(m => !CommitSuffix.IsMatch(text, m.Index + m.Length))) is { HasValue: true } asked
            ? asked
            : Highest(named);

    static Maybe<Version> Highest(IEnumerable<Match> matches) =>
        matches
            .Select(m => Version.TryParse(m.Groups["v"].Value, out var version) ? version : null)
            .OfType<Version>()
            .OrderByDescending(v => v)
            .FirstOrDefault() is { } highest ? Maybe.From(highest) : Maybe<Version>.None;

    /// <summary>
    /// Whether the question asks for an update this build carries out (see the rule): the version it asks for
    /// (AskedVersion) is one this build has reached, or, naming none, it is a deploy hand-over that asks nothing else.
    /// </summary>
    public static bool AsksForThisUpdate(TaskItem task, RunningBuild build) =>
        AskedVersion(task.Question.Value) is { HasValue: true } named
            ? Version.TryParse(build.Version, out var running) && named.Value <= running
            : task.QuestionIsDeploy && !AskedPullRequests.AsksSomethingElse(task.Question.Value);

    /// <summary>
    /// The questions the running build settles now (see the rule above), each with the task, the question as read (so a
    /// new ask that lands meanwhile is not the one settled, TaskBoard.SettleQuestion), the thread line and the wake text.
    /// </summary>
    public static IReadOnlyList<RunningSettlement> Settlements(TaskBoard board, RunningBuild build,
        IReadOnlyDictionary<string, PullRequestArrival> facts, DateTimeOffset runningSince) =>
        board.Tasks
            .Where(task => Settles(task, build, facts, runningSince))
            .Select(task => (Task: task, Ours: Ours(task, build, facts)))
            .Select(x => new RunningSettlement(x.Task.Id, x.Task.Question.Value, Note(build, x.Ours), WakeText(build, x.Ours)))
            .ToArray();

    /// <summary>Whether the running build settles the task's question (see the rule in the header).</summary>
    public static bool Settles(TaskItem task, RunningBuild build, IReadOnlyDictionary<string, PullRequestArrival> facts,
        DateTimeOffset runningSince) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true, QuestionOptions.Count: 0 }
        && AsksForThisUpdate(task, build)
        && (task.WaitingSince.GetValueOrDefault(task.Raised) < runningSince || NamesTheInstall(task, build))
        && Ours(task, build, facts).Count > 0
        && AskedPullRequests.In(task.Question.Value).All(link => task.PullRequests.Any(p => p.Key == link.Key))
        // A question that asks something besides the install (a "?" outside its links) is a decision, and no version
        // makes it (Deskbar-reports #28, see A QUESTION THAT ALSO ASKS FOR DECISIONS above).
        && !AskedPullRequests.AsksSomethingElse(task.Question.Value)
        // Arrived, not Of: whether the change runs, not whether the line shows the disc (Of takes it off a task the user
        // wrote on after an earlier deploy report, task b6c34eb5, and that task's update question must still settle).
        && RunningChanges.Arrived(task, build, facts).Stage == DeliveryStage.Running;

    // A deploy hand-over that names THIS build's version (task 23b1f7de, THE HAND-OVER THAT RACED THE UPDATE): it asks for
    // that very install, so it is settled even when asked after this build started. Exactly this version, not merely one
    // it has reached (review finding): a hand-over asked after the start that names a lower number is about something
    // else ("update Claude Code to 2.1.40", "2.1.40" being below 2.6.158), and the age rule must still guard it. Nor may
    // it ask anything more ("install v2.6.158, then does the chip turn violet?"), which AsksForThisUpdate does not check
    // when a version is named.
    static bool NamesTheInstall(TaskItem task, RunningBuild build) =>
        task.QuestionIsDeploy
        && AskedVersion(task.Question.Value) is { HasValue: true } named
        && Version.TryParse(build.Version, out var running) && named.Value == running
        && !AskedPullRequests.AsksSomethingElse(task.Question.Value);

    // The task's recorded pull requests of this build's repository that the running build carries: what the thread line
    // and the session are told. Only the ones GitHub's answer says run here (PullRequestArrival.Running), so one closed
    // without a merge is not named. Deskbar-reports #50 (2026-12-12): this used to take every pull request of this
    // repository, and a task that recorded Deskbar #1042 (closed unmerged, replaced) beside the one that merged was told
    // "the running Deskbar is now 2.6.186, which carries ... Deskbar #1042". The comment here already said Running decides;
    // the code never read it. Settles needs the change to run as a whole (RunningChanges.Arrived), so every pull request
    // that shipped here has an answer with Running true, and the list is never empty when it settles.
    static IReadOnlyList<PullRequestLink> Ours(TaskItem task, RunningBuild build, IReadOnlyDictionary<string, PullRequestArrival> facts) =>
        RunningChanges.Watched(task).Where(l => build.Builds(l) && facts.TryGetValue(l.Key, out var fact) && fact.Running).ToArray();

    /// <summary>
    /// Deskbar's line in the thread: "Question settled: this Deskbar runs 2.6.77, which carries [Deskbar #697](...)." No
    /// author or time: the thread's header shows both (task aa42794f).
    /// </summary>
    public static string Note(RunningBuild build, IReadOnlyList<PullRequestLink> links) =>
        $"Question settled: this Deskbar runs {build.Version}, which carries {Joined(links.Select(l => $"[{l.Label}]({l.Url})").ToArray())}.";

    /// <summary>
    /// What the session hears: its change runs in this Deskbar, which is the deploy's evidence, so it reports the deploy
    /// and finishes in the briefing's order. The version and commit are given so the report can quote them.
    /// </summary>
    public static string WakeText(RunningBuild build, IReadOnlyList<PullRequestLink> links) =>
        $"Your question is settled: the running Deskbar is now {build.Version}+{build.Commit}, which carries "
        + Joined(links.Select(l => $"{l.Label} ({l.Url})").ToArray())
        + ". That is the deploy: report it with task deployed (the running version is the evidence), then finish as your briefing says. The question is answered already, so do not run task answered or ask again.";

    // "a", "a and b", "a, b and c".
    static string Joined(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
}

/// <summary>
/// A question the running build settles (RunningQuestions.Settlements): the task, the question as it was read, Deskbar's
/// line for the thread, and what the session is told.
/// </summary>
public sealed record RunningSettlement(Guid TaskId, string Question, string Note, string Wake);
