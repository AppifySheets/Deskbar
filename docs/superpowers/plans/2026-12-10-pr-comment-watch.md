# PR comment watch (part 1 of 2) Implementation Plan

[Deskbar task a0014b69](https://deskbar.app/task#a0014b69-768d-4f4c-9f31-d26e78eaa2a3)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The issue watch also follows pull requests' conversation comments: a session's own pull request hears others'
comments, a session that comments on someone's pull request (`gh pr comment`) hears the reply, and the watch asks GitHub
once per repository per minute instead of twice per thread.

**Architecture:** A pull request becomes a second kind of `IssueLink` (`IssueKind.PullRequest`) with two new sides,
`Author` and `Asked`, so `TaskIssues.Step`, the thread lines and `TaskService.IssueLooked` work unchanged. A comment
filter keeps strangers and bots out. `IssueWatchPoll` first asks each repository which of its threads changed since the
last tick and looks only at those. Part 2 (the inbox: assignment with the `claude` label, team intake, claims, new tasks
and starts) gets its own plan after this one merges.

**Tech Stack:** C# / .NET 10, System.Reactive, CSharpFunctionalExtensions, xUnit, `gh` CLI.

**Spec:** `docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md` (sections "The flow" steps 1, 3, 5, 10, 11;
"Rules"; "Where it shows"). Read it first.

## Global Constraints

- Comments wake a session only when `author_association` is `OWNER`, `MEMBER` or `COLLABORATOR`, and never a bot's
  (`user.type` is `Bot`, or the login ends in `[bot]`). This applies to issues too.
- Pull request markers: `<!-- deskbar:author -->` (own or handed-over pull request) and `<!-- deskbar:asker -->` (one the
  session asked on). Issue markers `<!-- deskbar:business -->` / `<!-- deskbar:executor -->` stay as they are.
- A task's own pull request is watched for comments only while it is open and its task is not Done. A task's deploy pull
  requests (`task pr --deploy`) are never watched for comments.
- An own pull request gets no close or reopen line from this watch (RepoWatch reports the merge); an asked one gets one
  line when merged ("was merged") or closed.
- Stored issues read back unchanged; a stored pull request link reads back.
- Comments in code are long on purpose and carry the why (repository CLAUDE.md). No real people's names anywhere in the
  repository. C# style: `var`, expression bodies, immutable records, `Result`/`Maybe` from CSharpFunctionalExtensions.
- Tests: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Issue"` for Core; Windows tests only through
  `pwsh scripts/test-hidden.ps1`, never on Petre's desktop. Before the PR: `dotnet build Deskbar.sln -c Release -warnaserror`.
- The PR changes `src/`, so it carries a `## Release notes` section for users and no version.

## Review Focus

1. A busy public pull request (Deskbar's own) gets a comment from a stranger or from a CI bot: no wake, no thread line.
2. Deskbar starts with dozens of own pull requests already carrying old comments: none of those comments wakes anyone
   (pre-existing pull requests are seeded, not told).
3. A session answers on its own pull request with `gh pr comment`: no "asked" entry is added, and its own comment does
   not wake it (same login, or its own marker).
4. Two of Petre's sessions on one login: the asker's question (marked `deskbar:asker`) wakes the author's session, and the
   author's answer (marked `deskbar:author`) wakes the asker; neither wakes itself.
5. A repository look fails (gh offline): the next good tick looks at every watched thread of that repository, so nothing
   said meanwhile is lost.

Each line has its test in the task that owns the code (Tasks 2, 3, 5, 2/3, 4).

---

### Task 1: A pull request is a kind of watched thread

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskIssues.cs` (`IssueLink`, `IssueSide`, `In`, new `Thread`)
- Modify: `src/Deskbar.Core/Tasks/JsonTaskStore.cs:266-299, 453-454, 577-580, 719-745` (IssueDto side strings, read through `TaskIssues.Thread`)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueStoreTests.cs`, `tests/Deskbar.Core.Tests/Tasks/TaskIssuesTests.cs`

**Interfaces:**
- Produces: `public enum IssueKind { Issue, PullRequest }`;
  `public sealed record IssueLink(string Owner, string Repo, int Number, IssueKind Kind = IssueKind.Issue)` with `Url`
  ending `/issues/{n}` or `/pull/{n}` by kind, `Key` unchanged (`owner/repo#n`, no kind: GitHub numbers issues and pull
  requests from one sequence), `Label` unchanged;
  `public enum IssueSide { Filed, Picked, Author, Asked }`;
  `public static IReadOnlyList<IssueLink> TaskIssues.Thread(string? text)`: every issue or pull request link in a text,
  each once, with its kind. `TaskIssues.In` stays issues-only (the `gh issue create` hook relies on it).
- Store side strings: `"filed"`, `"picked"`, `"author"`, `"asked"`; an unknown string reads as `"filed"` as today.

- [ ] **Step 1: Write the failing tests**
  - `TaskIssuesTests.Thread_reads_issue_and_pull_links`: `Thread("see https://github.com/o/r/pull/7 and https://github.com/o/r/issues/8")`
    is `[IssueLink("o","r",7,PullRequest), IssueLink("o","r",8,Issue)]`; `Thread("https://github.com/o/r/pull/7#issuecomment-1")`
    is one link, number 7; the PR link's `Url` is `https://github.com/o/r/pull/7`.
  - `TaskIssueStoreTests.Pull_request_thread_round_trips`: a task with `TaskIssue(IssueLink("o","r",7,PullRequest), Asked, 12, false, t)`
    saves and loads equal; `Author` likewise.
  - `TaskIssueStoreTests.Stored_issue_reads_unchanged`: an existing JSON entry `{"url":"https://github.com/o/r/issues/3","side":"picked","lastComment":5}`
    reads as `IssueKind.Issue`, `Picked`, `LastComment` 5.
- [ ] **Step 2: Run them, expect FAIL** (`Thread` and `IssueKind` do not exist).
  Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~TaskIssue"`
- [ ] **Step 3: Implement** the types above; `Thread` uses one regex over `/(issues|pull)/(\d+)`; the store reads every
  entry through `Thread(url).Take(1)` and writes `Side` as the four strings.
- [ ] **Step 4: Run them, expect PASS**, with the rest of the `~Issue` filter still green.
- [ ] **Step 5: Commit** `feat: a pull request can be a watched thread on a task`

### Task 2: Strangers and bots never wake a session

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskIssues.cs` (`CommentsJq`, `Parse`, `IssueComment`, `FromOtherSide`)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssuesTests.cs`

**Interfaces:**
- Produces: `IssueComment(long Id, string Login, string Body, string Url, DateTimeOffset? Created = null, string Association = "", bool Bot = false)`;
  `CommentsJq` = `.[] | {id, login: .user.login, body, url: .html_url, created: .created_at, association: .author_association, bot: (.user.type == "Bot")}`;
  `public static bool TaskIssues.Trusted(IssueComment c)`: association is OWNER, MEMBER or COLLABORATOR (ordinal,
  ignoring case), not `Bot`, login not ending `[bot]`. `FromOtherSide` returns false for an untrusted comment before
  anything else.

- [ ] **Step 1: Failing tests**
  - `Stranger_comment_is_not_the_other_side`: association `NONE` (and `CONTRIBUTOR`), another login, no marker: `FromOtherSide` false.
  - `Bot_comment_is_not_the_other_side`: association `MEMBER`, `Bot` true: false; login `github-actions[bot]`, `Bot` false: false.
  - `Member_comment_is_the_other_side`: association `MEMBER`, another login: true (today's behaviour kept).
  - `Parse_reads_association_and_bot`: a comment line with `"association":"COLLABORATOR","bot":true` parses to those values;
    a line without them parses to `""` and false.
  - Review Focus 1: `Step_tells_nothing_from_strangers`: `Step` over a stranger's and a bot's new comments yields no `NewComments`.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement** as in Interfaces. Update existing tests' comment fixtures that relied on unmarked comments
  from another login with no association: give them `MEMBER`.
- [ ] **Step 4: Run the `~Issue` filter, expect PASS.**
- [ ] **Step 5: Commit** `fix: only members' comments wake a session, never a bot's`

### Task 3: Sides and markers for pull requests

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskIssues.cs` (`OwnMarker`, `Step`, `Note`, `Nudge`, `ClosedNote`, new markers)
- Modify: `src/Deskbar.Core/Tasks/TaskBoard.cs:280-283` (`AddIssue`), `TaskBoard.AddPullRequest`
- Modify: `src/Deskbar.Core/Tasks/TaskService.cs` (`IssueLooked`, a start-up seed of pre-existing own pull requests)
- Modify: `src/Deskbar.Core/Tasks/RepoWatch.cs:626` (`WatchNudge.StartsNew`)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssuesTests.cs`, `tests/Deskbar.Core.Tests/Tasks/TaskIssueHookTests.cs` (or a new `TaskPullThreadTests.cs`)

**Interfaces:**
- Produces: `TaskIssues.AuthorMarker = "<!-- deskbar:author -->"`, `TaskIssues.AskerMarker = "<!-- deskbar:asker -->"`;
  `OwnMarker(IssueSide)`: Filed business, Picked executor, Author author, Asked asker.
- `TaskBoard.AddIssue(id, link, side, now)`: `Asked` starts like `Picked` (`LastComment` null, `Since` now); `Author`
  likewise (a pull request opened now has no comments to flood).
- `TaskBoard.AddPullRequest(id, link, now)` also adds `TaskIssue(IssueLink(owner, repo, n, PullRequest), Author, null, false, now)`
  when the task has no thread with that key. Deploy pull requests (`AddDeployPullRequest` or the `--deploy` path) add none.
- `TaskService.SeedOwnPullThreads()`, called once at start: every open task's own pull requests that have no thread get
  `TaskIssue(..., Author, LastComment: null, Closed: false, Since: null)`, which `Step` seeds silently at the first look.
- `Step` for `Author`: never reports `ClosedReason` or `Reopened` (still remembers `Closed`). For `Asked`: a close is
  reported; `IssueFacts` gains `bool Merged` (from the issue JSON's `pull_request.merged_at` not null), and
  `ClosedNote`/`Nudge` say "was merged" for it.
- `public bool WatchNudge.StartsNew { get; init; }`: set by `IssueLooked` for `Asked`, `Picked` and `Filed` threads
  (not `Author`); read in Task 5.
- `Note`/`Nudge` say "pull request" for `PullRequest` kind, "issue" otherwise. The nudge for `Author` adds: "Answer on the
  pull request with `gh pr comment`, starting with the line `<!-- deskbar:author -->`; a question that needs your user goes
  to them with task ask first." For `Asked`: "...starting with `<!-- deskbar:asker -->`."

- [ ] **Step 1: Failing tests**
  - `Author_thread_says_nothing_of_close`: `Step` on an `Author` thread whose facts turn closed: `Tells` false, `Issue.Closed` true.
  - `Asked_thread_says_merged`: `Asked`, facts closed with `Merged` true: `ClosedNote` contains "was merged".
  - `Markers_by_side`: `OwnMarker(Author)` and `OwnMarker(Asked)` are the two strings above.
  - Review Focus 4: `Same_login_sides_hear_each_other`: me = "p"; an `asker`-marked comment by "p" is the other side for an
    `Author` thread and not for an `Asked` one; an `author`-marked one the reverse.
  - `Opening_a_pull_request_watches_its_comments`: `AddPullRequest` gives the task one `Author` thread with `Since` now;
    calling it twice keeps one.
  - Review Focus 2: `Pre_existing_pull_requests_are_seeded`: a board with an open task holding a pull request and no
    thread; after `SeedOwnPullThreads`, a first `IssueLooked` with three old member comments adds no thread line and sends
    no nudge.
  - `Nudge_starts_new_only_for_asked_threads`: `IssueLooked` on an `Asked` thread sends a `WatchNudge` with `StartsNew`
    true; on an `Author` thread false.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement** as in Interfaces; `IssueFacts` gets `Merged` with default false so `Parse` and its tests keep
  compiling; `Parse` reads `pull_request.merged_at`.
- [ ] **Step 4: Run the `~Issue` filter and `~RepoWatch`, expect PASS.**
- [ ] **Step 5: Commit** `feat: a task's own pull request hears others' comments`

### Task 4: One look per repository, then only the threads that changed

**Files:**
- Modify: `src/Deskbar.Core/Tasks/IssueWatchPoll.cs` (whole class: watch list, repository step, failure handling)
- Modify: `src/Deskbar.Windows/Claude/GitHubCli.cs` (new `Changed`)
- Modify: `src/Deskbar.App/App.xaml.cs:2756` (wiring)
- Test: `tests/Deskbar.Core.Tests/Tasks/IssueWatchPollTests.cs`

**Interfaces:**
- Consumes: `IssueLink.Kind`, `IssueSide` from Tasks 1 and 3.
- Produces: `GitHubCli.Changed(string owner, string repo, DateTimeOffset since) -> Task<Result<IReadOnlyList<int>>>`:
  `gh api --paginate "repos/{owner}/{repo}/issues?state=all&since={since:o}&per_page=100" --jq ".[].number"`
  (issues and pull requests whose `updated_at` moved: a comment, a close, a reopen, a merge all move it).
  `IssueWatchPoll` constructor gains `Func<string, string, DateTimeOffset, Task<Result<IReadOnlyList<int>>>> changed`.
- Rules (my call in the spec's "How long, and how often"):
  - Watched threads: issues and `Asked`/`Picked`/`Filed` pull requests of open tasks; `Author` threads only when the
    task is not Done and the thread is not `Closed`. Deploy pull requests are never threads (Task 3).
  - Per repository (lower-case `owner/repo`), the poll keeps in memory the start time of its last good look. A
    repository with no good look yet (first tick after start, or after a failure) looks at all its watched threads.
    Otherwise it asks `changed(owner, repo, lastGood - 2 minutes)` and looks only at watched threads whose number is in
    the answer. A failed `changed` leaves `lastGood` as it was and looks at nothing in that repository this tick.
  - `ClosedEvery` goes: a closed thread's change moves `updated_at` like any other.
  - Each look is the existing `look(IssueLink)` (two calls) and lands in `TaskService.IssueLooked` as today.

- [ ] **Step 1: Failing tests** (TestScheduler, fake `changed` and `look`, as the existing tests do)
  - `First_tick_looks_at_every_thread_once`.
  - `Later_tick_looks_only_at_changed_threads`: two threads in `o/r`, `changed` answers `[7]`: only #7 is looked at; the
    `since` passed is the first tick's start minus 2 minutes.
  - `One_changed_call_per_repository`: three threads across two repositories: two `changed` calls per tick.
  - Review Focus 5: `Failed_repository_look_rechecks_all_later`: tick 2's `changed` fails, tick 3's succeeds: tick 3's
    `since` is still tick 1's start minus 2 minutes.
  - `Done_task_own_pull_request_is_not_watched`: an `Author` thread on a Done task is never looked at; an `Asked` one is.
  - Remove or rewrite the `ClosedEvery` tests.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement** `GitHubCli.Changed` and the poll rules; wire `GitHubCli.Changed` in `App.xaml.cs`.
- [ ] **Step 4: Run `~IssueWatchPoll`, expect PASS.**
- [ ] **Step 5: Commit** `perf: the thread watch asks each repository once a minute`

### Task 5: Asking on a pull request, and a reply that finds no running session

**Files:**
- Modify: `src/Deskbar.App/ClaudeHooks.cs:227` (`CreatingCommands` adds `"gh pr comment*"`)
- Modify: `src/Deskbar.Core/Tasks/TaskIssues.cs` (new `Commented`)
- Modify: `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs:403-416` (`PullRequestsOpened`), `:1233-1241` (`task issue`)
- Modify: `src/Deskbar.Core/Control/RemoteControl.Tasks.cs:263-271` (`task issue <id> <url>`)
- Modify: `src/Deskbar.Core/Control/ControlUsage.cs:250-257`
- Modify: `src/Deskbar.Core/Tasks/SessionBriefing.cs:750-768` (`Opened`, `IssuesHint`)
- Modify: `src/Deskbar.App/CommentWaker.cs:285-310, 745-752` (a watch nudge with `StartsNew` may start a new session)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueHookTests.cs`, a CommentWaker test beside the existing StartNew ones

**Interfaces:**
- Consumes: `TaskIssues.Thread`, `IssueSide.Asked`, `WatchNudge.StartsNew`.
- Produces: `TaskIssues.Commented(Maybe<string> command, string output) -> IReadOnlyList<IssueLink>`: when the command runs
  `gh pr comment` as a command of its own (same rule as `CreateCommand`), the pull request links in gh's output
  (`.../pull/N#issuecomment-...`), kind `PullRequest`.
- `PullRequestsOpened` adds each such link as `Asked` unless the task already has a thread or a pull request with that
  key; the hook's answer (`SessionBriefing.Opened`) gains: "Deskbar watches {labels} and wakes you with replies. Start
  every comment you write on it with the line `<!-- deskbar:asker -->`, and end your turn while you wait."
- `task issue <url>` accepts a pull request link and records it `Asked`; an issue link keeps today's sides. Usage text:
  `issue <url> [--filed]` "an issue or a pull request".
- `IssuesHint` lists open threads with their marker: "Deskbar watches stock #724 (start your comments with
  `<!-- deskbar:asker -->`) ...". `Author` threads are named only once they had a comment (to keep every prompt line short).
- CommentWaker: a watch delivery carries `MayStartNew = nudge.StartsNew`; the `startsNew` condition becomes
  `startNew is not null && (delivery.Reason == WakeReason.UserComment || delivery.MayStartNew)`, keeping the
  "joined only moments ago" and "moved to another task" guards. The new session's start is capped like a queued start.

- [ ] **Step 1: Failing tests**
  - `Gh_pr_comment_records_the_pull_request_as_asked`: hook event with command `gh pr comment 724 --repo o/r --body-file f`
    and output `https://github.com/o/r/pull/724#issuecomment-99`: the task gets one `Asked` thread `o/r#724`.
  - Review Focus 3: `Commenting_on_own_pull_request_adds_nothing`: the task already has pull request `o/r#724`: no thread
    added (the `Author` one from Task 3 stays the only one).
  - `Task_issue_takes_a_pull_request_link`: `task issue https://github.com/o/r/pull/5 --session s`: `Asked` thread.
  - `Echo_is_not_a_comment_command`: `echo gh pr comment` records nothing.
  - CommentWaker: `Watch_nudge_that_may_start_new_starts_one_when_none_resumes`, and its pair for `StartsNew` false: nothing started.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement** as in Interfaces. The hook filter change is synced by `ClaudeHooks`' existing settings sync.
- [ ] **Step 4: Run Core `~Issue`, `~ClaudeHook`, and the CommentWaker tests via `pwsh scripts/test-hidden.ps1` if they
  live in `Deskbar.Windows.Tests`; expect PASS.**
- [ ] **Step 5: Commit** `feat: a session that comments on a pull request hears the reply`

### Task 6: Chips, docs, release notes

**Files:**
- Modify: `src/Deskbar.App/TasksWindow.InboxPage.cs:746-753, 1079-1082` (chips and `IssueTip`)
- Modify: `README.md` (the tasks section's line on issues) and `docs/superpowers/notes/manual-test-script.md` (live steps)
- Test: `tests/Deskbar.Windows.Tests` only if an `IssueTip` test exists; otherwise none (text only)

**Interfaces:**
- `Author` threads draw no chip of their own (the pull request chip is there); the pull request chip's tooltip gains
  ", watched for comments". `Asked` threads draw a pull request chip (the PR icon the pull request chips use, `Link.Label`,
  opens `Link.Url`) with tooltip "Asked on from this task, watched for replies" (", merged" / ", closed" once closed).
- Manual test steps PC1-PC5 in the manual test script: own pull request hears a member's comment; a bot comment wakes
  nothing; `gh pr comment` on another pull request then a reply wakes the asker; the asker's session ended before the
  reply: a new one starts; Petre's two sessions on one login talk with markers.

- [ ] **Step 1: Implement the chip and tooltip changes; build Release with `-warnaserror`.**
  Run: `dotnet build Deskbar.sln -c Release -warnaserror`  Expected: 0 warnings, 0 errors.
- [ ] **Step 2: Write the README line and the manual steps.**
- [ ] **Step 3: Run the whole Core suite and the hidden-desktop suite.**
  Run: `dotnet test tests/Deskbar.Core.Tests` and `pwsh scripts/test-hidden.ps1`  Expected: all green.
- [ ] **Step 4: Commit** `feat: pull request threads on the task's chips`

The PR body's `## Release notes`: "Claude sessions now hear comments on pull requests. A session's own pull request wakes
it when a colleague comments, and a session that comments on someone else's pull request wakes when they reply, even if
it had ended. Comments from people outside the repository and from bots never wake a session."
