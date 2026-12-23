using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>One pull request the merge loop could not merge: its repository ("owner/name"), number and the loop's line.</summary>
public sealed record MergeLoopFailure(string Repository, int Number, string Line)
{
    /// <summary>The key a task's PullRequestLink has for it (PullRequestLink.Key), to find the task that owns it.</summary>
    public string Key => $"{Repository}#{Number}".ToLowerInvariant();
}

// THE MERGE LOOP BUTTON (Deskbar task e9aff00f, "Generate PR loop"). The user, in order:
//   "a script that automatically goes through all the open PRs and starts merging them, without naming each PR number";
//   "When I press the merge loop button, it should open an assistant chat window. It shouldn't spend time thinking about
//    generating the script: it should automatically come up with a script that covers all open PRs that are not drafts,
//    and put it in the corresponding assistant's chat window with a "Run here" button. When I press Run here and
//    everything merges, that chat window should react to any conflicts or other problems that come up";
//   "the loop should merge all the open PRs that aren't drafts, not only the ones with passing checks";
//   "when a PR hits a conflict or other problem, the chat should hand the rebase to that PR's own task".
// So, unlike MergeCommands (the pull requests a task ASKED him to merge, numbered when the text is written):
//   * WRITTEN BY CODE, no model turn: Message is a fixed text around Script, posted on the project assistant's page as
//     Deskbar's card (ManagerMessage.FromDeskbar) with only a Run here button (CommandRunner.HereOnly).
//   * NO NUMBERS IN IT: the script names only the repositories (Repositories: those the project's tasks have pull
//     requests in, the one place Deskbar knows a project's repositories from) and asks GitHub, when it runs, for every
//     open pull request there that is not a draft. Checks are not looked at, but for the repositories under HELD UNTIL below: GitHub itself refuses a merge its branch
//     protection forbids, and that refusal is one of the failures the assistant hands on.
//   * ONE AT A TIME, never stopping on a failure: after each merge GitHub works the next one's mergeability out again
//     (a conflict can appear only once the one before landed), so the loop waits for that to settle (UNKNOWN), tries a
//     Rebase and merge (the repositories' rule: never squash), prints MERGED or FAILED with GitHub's reason, and goes on.
//   * HELD WHILE MAIN IS RED (Deskbar-reports #172): right before each merge the script asks Deskbar whether the pull
//     request's main is red (`task red-main holds`, RepoWatch.HeldByRedMain). One that does not fix it is printed as HELD
//     with the reason and skipped, so a loop stops piling merges onto a red main; the fix itself goes through. Asked per
//     merge, not once when the card is written, since main can go red while the loop runs. When Deskbar gives no answer
//     the loop says so and merges as before. A run that held any exits 1, so its block stays for the run after green.
//   * HELD UNTIL ITS OWN TESTS ARE GREEN, in the repositories that require a check (Deskbar-reports #194,
//     RepoWatch.RequiredCheck: personalized-health alone). There the script reads the check from GitHub right before each
//     merge and prints HELD unless it passed, a fix for a red main and an unreadable check included. The commit is read
//     before its check and named in the merge, so a push in between is refused instead of merged untested. This narrows
//     the "not only the ones with passing checks" above for that repository; in every other one the script is unchanged.
//     Its HELD lines are handed on like failures when the session has something to fix (red, never ran), not while the
//     check only has to finish.
//   * THE REACTION: the run's reply goes to the project's assistant (ManagerActions.Send), with HandOff after it: for each
//     FAILED line, the task that owns that pull request, found by code from the tasks' pull requests, so the assistant
//     only has to comment there (or file a task for a pull request no open task has). The assistant never merges, rebases
//     or pushes: the pull request's own session does the rebase, the user merges.
public static class MergeLoop
{
    /// <summary>The project line's button label.</summary>
    public const string Label = "Merge loop";

    /// <summary>How many pull requests one repository's listing asks GitHub for; more than any project has open.</summary>
    public const int ListLimit = 100;

    // A repository as gh takes it: owner/name, letters, digits, '.', '_' and '-' only. Anything else is left out of the
    // script, so nothing a task stored can put shell syntax into a command the user runs.
    static readonly Regex RepositoryShape = new(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

    // A failure line the script prints: "FAILED owner/name#12 (CONFLICTING): what gh said".
    static readonly Regex FailedLine = new(@"^FAILED (?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#(?<n>\d+)\b.*$", RegexOptions.Compiled | RegexOptions.Multiline);

    // A line for a held pull request: "HELD owner/name#12: main is red: ...", or one of TestsHeldLine's.
    static readonly Regex HeldLine = new(@"^HELD [A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+#\d+: ", RegexOptions.Compiled | RegexOptions.Multiline);

    // A line for one its own required check holds (TestsGuard): "HELD owner/name#12: its "Tests passed" check is red".
    static readonly Regex TestsHeldLine = new(@"^HELD (?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#(?<n>\d+): its ""[^""\r\n]+"" check (?<why>is red|never ran|is still running|could not be read)\b.*$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// Every "owner/name" the given tasks (open or closed) have a pull request or a deploy pull request in, lower-cased,
    /// each once, sorted. Not yet the loop's list: <see cref="Repositories(TaskBoard, IReadOnlyList{TaskProject}, TaskProject)"/>
    /// keeps only those the project owns.
    /// </summary>
    public static IReadOnlyList<string> Repositories(IEnumerable<TaskItem> tasks) =>
        tasks.SelectMany(RepositoriesOf)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

    // Deskbar task 20813a7f ("iam.ge assistant should not be merging deskbar prs"): the iam.ge project's loop listed
    // appifysheets/deskbar because one iam.ge task once opened a Deskbar pull request, and its Run here merged Deskbar's
    // pull requests. A repository a project's tasks only visited is not the project's to merge. So each repository
    // belongs to the project (or projects, on a tie) whose tasks have the most pull requests there, counted as TASKS (a
    // task with five pull requests in one repository counts once), and a project's loop covers only the repositories it
    // owns. A repository no other project has tasks in stays with the project that has any, so nothing a project's
    // tasks work in alone drops out.
    /// <summary>
    /// The repositories the loop covers for <paramref name="project"/>: of those its tasks have pull requests in
    /// (<see cref="Repositories(IEnumerable{TaskItem})"/>), the ones no other project in <paramref name="projects"/> has
    /// more tasks in. A tie keeps the repository in every tied project.
    /// </summary>
    public static IReadOnlyList<string> Repositories(TaskBoard board, IReadOnlyList<TaskProject> projects, TaskProject project)
    {
        // Tasks per repository, per project. Workspaces belong to one project at most (a workspace is in one bar group at most),
        // so no task is counted for two projects. The asked-for project is added if the list does not hold it.
        var perProject = projects.Append(project).DistinctBy(p => p.Id)
            .Select(p => (p.Id, Counts: TaskProjects.Scope(board, p).Tasks
                .SelectMany(t => RepositoriesOf(t).Distinct())
                .GroupBy(r => r)
                .ToDictionary(g => g.Key, g => g.Count())))
            .ToArray();
        var own = perProject.First(p => p.Id == project.Id).Counts;
        return own
            .Where(mine => perProject.All(other => other.Counts.GetValueOrDefault(mine.Key) <= mine.Value))
            .Select(mine => mine.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // The repositories one task has a pull request or a deploy pull request in, lower-cased (PullRequestLink.Repository),
    // only those shaped like owner/name.
    static IEnumerable<string> RepositoriesOf(TaskItem task) =>
        task.PullRequests.Concat(task.DeployPullRequests)
            .Select(p => p.Repository)
            .Where(r => RepositoryShape.IsMatch(r));

    /// <summary>
    /// The bash script: for each repository, every open pull request that is not a draft, oldest first, merged with Rebase
    /// and merge one at a time; a failure is printed with GitHub's reason and the loop goes on, and one held by a red main
    /// (RepoWatch.HeldByRedMain) or by its own required check (TestsGuard) is printed and skipped. Exits 1 when any failed or was held.
    /// </summary>
    public static string Script(IReadOnlyList<string> repositories) =>
        $$"""
        # Every open pull request that is not a draft, found on GitHub now, merged one at a time with Rebase and merge.
        # While a repository's main is red, only the pull requests that fix it merge; Deskbar knows which those are.
        deskbar="$APPDATA/Deskbar/deskbar.cmd"
        tries=6
        merged=0; failed=0; held=0
        for repo in {{string.Join(' ', repositories)}}; do
          if ! numbers=$(gh pr list --repo "$repo" --state open --limit {{ListLimit}} --json number,isDraft --jq '[.[] | select(.isDraft | not) | .number] | sort | .[]' 2>&1); then
            echo "FAILED $repo#0 (LIST): $(echo "$numbers" | tr '\n' ' ')"; failed=$((failed+1)); continue
          fi
          [ -z "$numbers" ] && echo "$repo: no open pull requests"
          for n in $numbers; do
            # GitHub works mergeability out again after each merge: wait for it to settle, up to a minute.
            for i in $(seq 1 12); do
              read -r mergeable base <<< "$(gh pr view "$n" --repo "$repo" --json mergeable,baseRefName --jq '.mergeable + " " + .baseRefName' 2>/dev/null)"
              [ "$mergeable" != "UNKNOWN" ] && break
              sleep 5
            done
            # Deskbar can be away for half a minute while it updates itself: ask again for up to a minute, once per run.
            for i in $(seq 1 $tries); do
              why=$("$deskbar" task red-main holds "$repo#$n" --base "${base:-main}" 2>/dev/null </dev/null); answered=$?
              [ $answered -eq 0 ] || [ "$i" -eq "$tries" ] && break
              sleep 10
            done
            if [ $answered -eq 0 ]; then
              if [ -n "$why" ]; then
                echo "HELD $repo#$n: $(echo "$why" | tr -d '\r' | tr '\n' ' ')"; held=$((held+1)); continue
              fi
            else
              tries=1
              echo "$repo#$n: Deskbar did not say whether main is red, so this one is not held for it"
            fi
        {{(repositories.Any(Guarded) ? "    match=()\n" : "")}}{{string.Concat(repositories.Select(TestsGuard))}}    if out=$(gh pr merge "$n" --repo "$repo" --rebase{{(repositories.Any(Guarded) ? " \"${match[@]}\"" : "")}} 2>&1); then
              echo "MERGED $repo#$n"; merged=$((merged+1))
            else
              echo "FAILED $repo#$n ($mergeable): $(echo "$out" | tr '\n' ' ')"; failed=$((failed+1))
            fi
            sleep 3
          done
        done
        echo "merged $merged, failed $failed, held $held"
        [ "$failed" -eq 0 ] && [ "$held" -eq 0 ]
        """;

    static bool Guarded(string repository) => RepoWatch.RequiredCheck(repository).HasValue;

    // The script's part for a repository that requires a check: read the commit, then its check, hold unless it passed, and
    // merge only that commit. gh's own words are told apart from its answer by the "check:" the jq puts in front; anything
    // else, gh failing included, is "could not be read", which holds too. Empty for every other repository.
    static string TestsGuard(string repository) =>
        RepoWatch.RequiredCheck(repository).Map(check => $$"""
                if [ "$repo" = "{{repository}}" ]; then
                  # Only a pull request whose "{{check}}" is green merges here, and only the commit it is green on.
                  head=$(gh pr view "$n" --repo "$repo" --json headRefOid --jq .headRefOid 2>/dev/null)
                  answer=$(gh pr checks "$n" --repo "$repo" --json name,bucket --jq '"check:" + ([.[] | select(.name == "{{check}}") | .bucket] | unique | join(","))' 2>&1)
                  case "$answer" in
                    check:pass) state="" ;;
                    check:*fail*) state="is red" ;;
                    check:*pending*) state="is still running" ;;
                    check:*|*"no checks reported"*) state="never ran, or was cancelled or skipped" ;;
                    *) state="could not be read: $(echo "$answer" | tr -d '\r' | tr '\n' ' ')" ;;
                  esac
                  [ -z "$state" ] && [ -z "$head" ] && state="could not be read: GitHub did not name its last commit"
                  if [ -n "$state" ]; then
                    echo "HELD $repo#$n: its \"{{check}}\" check $state"; held=$((held+1)); continue
                  fi
                  match=(--match-head-commit "$head")
                fi

            """).GetValueOrDefault("");

    /// <summary>
    /// The card Deskbar posts on the project assistant's page: what the loop does, and the script in a bash block, which
    /// the page draws with a Run here button.
    /// </summary>
    public static string Message(string project, IReadOnlyList<string> repositories) =>
        $"""
        **Merge loop for {project}.** Run here merges every open pull request that is not a draft in {Listed(repositories)}, one at a time with Rebase and merge, whatever its checks say{string.Concat(repositories.Where(Guarded).Select(r => $", except in {r}: there it merges only when its \"{RepoWatch.RequiredCheck(r).Value}\" check is green, and is held and listed otherwise"))}. While a repository's main is red, only the pull requests of the task fixing it merge; the others are held and listed, for another run once main is green. One GitHub refuses (a conflict, a required check, branch protection) is skipped and listed; when the run ends I hand each of those to its pull request's own task.

        ```bash
        {Script(repositories)}
        ```
        """;

    /// <summary>What a press says when the project's tasks name no repository, so there is nothing to loop over.</summary>
    public static string NoRepositories(string project) =>
        $"No task in {project} has a pull request yet, so Deskbar does not know which repositories to merge in.";

    /// <summary>The FAILED lines of a run's output (the script's own, MergeLoop.Script), each pull request once.</summary>
    public static IReadOnlyList<MergeLoopFailure> Failures(string output) =>
        FailedLine.Matches(output)
            .Select(m => new MergeLoopFailure(m.Groups["repo"].Value, int.Parse(m.Groups["n"].Value), m.Value.Trim()))
            .DistinctBy(f => f.Key)
            .ToArray();

    /// <summary>Whether a run's output has a HELD line for a pull request the loop left alone because its main is red.</summary>
    public static bool HeldAny(string output) => HeldLine.Count(output) > TestsHeldLine.Count(output);

    // The HELD lines of the required check, each pull request once: those whose session has something to do about it (red,
    // never ran), or the rest (still running, could not be read), which only need another run of the loop.
    static IReadOnlyList<MergeLoopFailure> TestsHeld(string output, bool forItsSession) =>
        TestsHeldLine.Matches(output)
            .Where(m => (m.Groups["why"].Value is "is red" or "never ran") == forItsSession)
            .Select(m => new MergeLoopFailure(m.Groups["repo"].Value, int.Parse(m.Groups["n"].Value), m.Value.Trim()))
            .DistinctBy(f => f.Key)
            .ToArray();

    // What the assistant does about a red main's HELD lines: nothing on the held pull requests' own tasks, whose sessions can do
    // nothing about main, and one word to the user about the merge that unblocks them.
    const string HeldRule =
        "Each HELD line that says a main is red is a pull request the loop left alone because it does not fix that main. "
        + "Do not hand those to their tasks and do not write merge commands for them. Tell the user which main is red, which "
        + "task fixes it, and that Run here merges the held ones once main is green.";

    /// <summary>
    /// What follows the run's reply to the project's assistant: nothing when every pull request merged, else the rule (hand
    /// each failure to its pull request's task, never merge or rebase itself) and, per failure, the task code found for it;
    /// the same for each one held by a red or absent check of its own, and only a word to the user for one whose check still
    /// runs or could not be read; and, when a red main held any, what to tell the user (HeldRule).
    /// </summary>
    public static string HandOff(string output, IReadOnlyList<TaskItem> tasks) =>
        string.Join("\n\n", new[] { FailuresHandOff(output, tasks), TestsHandOff(output, tasks), WaitingTests(output), HeldAny(output) ? HeldRule : "" }.Where(part => part.Length > 0));

    static string TestsHandOff(string output, IReadOnlyList<TaskItem> tasks) =>
        TestsHeld(output, forItsSession: true) is { Count: > 0 } held
            ? $"""
                The merge loop left these alone because their own check is not green, and it merges them only once it is. Hand each to the pull request's own task: `task comment <id> -` on it, quoting the HELD line and asking its session to get the check green (a red one is fixed; one that never ran may only be starting after a push, so it looks first, and otherwise needs a push, or a rebase when it conflicts) and then ask for the merge again. A pull request with no open task gets a new one, as `task add -` with the HELD line and its link, then `task start <id>`. Never merge, rebase or push anything yourself, and write no merge commands for them.

                {string.Join("\n", held.Select(f => $"- {f.Line}\n  {Owner(f, tasks)}"))}
                """
            : "";

    static string WaitingTests(string output) =>
        TestsHeld(output, forItsSession: false) is { Count: > 0 } held
            ? $"""
                These were left alone because their own check still runs or could not be read. Do not hand them to their tasks: tell the user that Run here merges them once the check is green.

                {string.Join("\n", held.Select(f => $"- {f.Line}"))}
                """
            : "";

    static string FailuresHandOff(string output, IReadOnlyList<TaskItem> tasks)
    {
        var failures = Failures(output);
        if (failures.Count == 0) return "";
        var lines = failures.Select(f => $"- {f.Line}\n  {Owner(f, tasks)}");
        return $"""
            This was the merge loop from your page (Deskbar wrote it; the user pressed Run here). Hand each failure below to the pull request's own task: `task comment <id> -` on it, quoting the FAILED line and asking its session to rebase (or fix what GitHub names) and push. A pull request with no open task gets a new one: `task add -`, titled for the pull request, the FAILED line and its link in the description, then `task start <id>` it. A FAILED line with #0 is a repository gh could not list: say so to the user. Never merge, rebase or push anything yourself. Then answer in a few lines: what merged, what failed, and where each failure went.

            {string.Join("\n", lines)}
            """;
    }

    // The task that owns a failed pull request, as the hand-off names it: an open one first, else the newest closed one.
    static string Owner(MergeLoopFailure failure, IReadOnlyList<TaskItem> tasks)
    {
        if (failure.Number == 0) return "no pull request: the repository could not be listed";
        var owners = tasks.Where(t => t.PullRequests.Concat(t.DeployPullRequests).Any(p => p.Key == failure.Key)).ToArray();
        var open = owners.Where(t => t.IsOpen).ToArray();
        var url = $"https://github.com/{failure.Repository}/pull/{failure.Number}";
        return open.Length > 0
            ? $"its task: {string.Join(", ", open.Select(t => $"{t.Id} \"{t.Title}\""))} ({url})"
            : owners.Length > 0
                ? $"its task {owners[^1].Id} \"{owners[^1].Title}\" is closed: file a new task for it ({url})"
                : $"no task has it: file a new task for it ({url})";
    }

    static string Listed(IReadOnlyList<string> repositories) =>
        repositories.Count == 1 ? repositories[0] : $"{string.Join(", ", repositories.Take(repositories.Count - 1))} and {repositories[^1]}";
}
