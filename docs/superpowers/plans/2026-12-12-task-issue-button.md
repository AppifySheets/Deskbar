# Start a Deskbar task from an issue or a pull request: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

[Deskbar task 05f05836](https://deskbar.app/task#05f05836-cbc4-424a-ab57-0a0ece9416c1)

**Goal:** A "Start a Deskbar task" button atop every task issue and every pull request a session opens; a click gives the clicker their own task tied to that thread, on their own board, without starting anything.

**Architecture:** The button is a badge linking to `https://deskbar.app/new#<thread url>` (deskbar-site), which hands `deskbar://new/<encoded url>` to the browser. `TaskLinkCommandLine` turns that into the control command `task new-from <url>`, and a Core class `TaskFromThread` opens the task that already holds the thread or makes a new one through the inbox's take path, placed by the inbox's placement (reading a companion issue's `deskbar:repo`). A thread the inbox could hand to another PC marks the task unclaimed; pressing Start then runs the inbox's claim first. PR 1's parked minors close out here.

**Tech Stack:** C# / .NET 10, WPF, System.Reactive, CSharpFunctionalExtensions, xunit + Microsoft.Reactive.Testing; deskbar-site is static HTML and JS on GitHub Pages.

**Spec:** `docs/superpowers/specs/2026-12-10-task-issue-design.md` ("The button", "With the comment watch and the inbox", "Rollout"). PR 1 plan: `docs/superpowers/plans/2026-12-11-task-issue.md`.

## Global Constraints

- The button markdown is exactly `[![Start a Deskbar task](https://deskbar.app/badge/start-task.svg)](https://deskbar.app/new#<thread url>)`.
- The app verb is `deskbar://new/<Uri.EscapeDataString(thread url)>`; `deskbar:new/...` is accepted too, as `deskbar:task/...` is.
- A click accepts only `https://github.com/<owner>/<repo>/issues/<n>` or `.../pull/<n>` (case-insensitive host, no other host, no query or fragment kept). Anything else is refused with a message and changes nothing.
- A click never starts a session and never writes to GitHub. Only Start, pressed in Deskbar, may claim and start.
- A click on a thread that a task on this board already holds as Briefing or Picked opens that task; no duplicates.
- The deskbar-site PR (Task 1) merges before this PR ships, so the button never points at a 404.
- No em dashes in any copy, comment or doc. UI copy in sentence case. No real people's names.
- Comments carry the why and name the spec, as in the rest of the code.
- Tests run on CI; locally only `--filter` runs of the tests a task writes, and never `Deskbar.Windows.Tests` (CI or a hidden desktop only). Before each commit, `dotnet build Deskbar.sln -c Release -warnaserror` passes.

## Review Focus

1. A crafted `deskbar://new/` link (a non-GitHub URL, `javascript:`, a double-encoded URL, a GitHub URL with extra path, a gist) must be refused without making a task: Task 2 tests these.
2. The clicker cannot read the thread (a private repository they have no access to, gh signed out): a message on the task page area, no half-made task. Task 4 tests a failed read.
3. The PR body edit must not lose what the session wrote, and must not add a second button when the hook fires twice or the session edits the body later: Task 6 tests a body that already carries the marker and one that changed between read and write (the edit re-reads right before writing).
4. Clicking one's own issue opens one's own task, not a Picked copy of it: Task 4 tests a thread held as Briefing.
5. A click-made task on an intake issue must not wake or be taken by this PC's inbox before Start: Task 5 tests `Decide` with only an unclaimed holder.

---

### Task 1: deskbar-site, the `/new` page and the badge (repository AppifySheets/deskbar-site)

**Files** (in a worktree of `E:\repos\deskbar-site`, branch `new-task-page` from origin/main):
- Create: `site/new/index.html`, `site/new/open.js` (the pattern of `site/task/index.html` and `site/task/open.js`)
- Create: `site/badge/start-task.svg`
- Modify: `site/sitemap.xml` only if `site/task` is listed there (follow it)

**Interfaces:**
- Produces: `https://deskbar.app/new#<thread url>` reads the fragment, decodes it, accepts it only when it matches `^https://github\.com/[\w.-]+/[\w.-]+/(issues|pull)/\d+$` (case-insensitive host), and sets `location.href = "deskbar://new/" + encodeURIComponent(url)`. A refused fragment shows "This link does not name a GitHub issue or pull request." The page always shows how to get Deskbar (the link the task page uses) for someone who does not have it.
- The badge: a flat 20 px high SVG reading "Start a Deskbar task", Deskbar's accent colour, readable on GitHub light and dark.

- [ ] **Step 1:** Copy the task page's structure, script loading and styles; replace the id parsing with the URL check above.
- [ ] **Step 2:** Run the site's own check (`.github/workflows/check.yml` names it; run it locally the same way). Expected: pass.
- [ ] **Step 3:** Commit `feat: a page that starts a Deskbar task from a GitHub issue or pull request, and its badge`, push, open the PR with the task link at the top. Merge is the user's; it must merge before Task 7's PR ships.

### Task 2: The `new` verb

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskLink.cs`, `src/Deskbar.App/TaskLinkCommandLine.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskLinkTests.cs`

**Interfaces:**
- Produces in `TaskLink`:
  - `public const string NewPage = "https://deskbar.app/new";`
  - `public static string NewWeb(IssueLink thread)` gives `NewPage + "#" + <thread url>`
  - `public static string NewApp(IssueLink thread)` gives `deskbar://new/` + escaped url
  - `public static string StartButton(IssueLink thread)` gives the button markdown of the Global Constraints
  - `public static Maybe<IssueLink> ThreadOf(string? link)` accepts `deskbar://new/<escaped>`, `deskbar:new/<escaped>` and the bare GitHub URL; returns the issue or pull request link (`IssueKind.PullRequest` for `/pull/`), owner and repo lower-cased
  - `TaskIdOf` and `Is` keep refusing every `new/` form
- `TaskLinkCommandLine.Run`: a `ThreadOf` hit sends `["task", "new-from", <url>]`; the retry, start-if-not-running and message-box paths stay as for `open`. A miss on both `TaskIdOf` and `ThreadOf` shows the existing refusal.

- [ ] **Step 1: Failing tests**

```csharp
[Theory]
[InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2FAppifySheets%2FDeskbar%2Fissues%2F12", "appifysheets", "deskbar", 12, IssueKind.Issue)]
[InlineData("deskbar:new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fpull%2F7", "o", "r", 7, IssueKind.PullRequest)]
public void A_new_link_names_its_thread(string link, string owner, string repo, int number, IssueKind kind)
[Theory]
[InlineData("deskbar://new/https%3A%2F%2Fevil.example%2Fo%2Fr%2Fissues%2F1")]
[InlineData("deskbar://new/javascript%3Aalert(1)")]
[InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fissues%2F1%2Fextra")]
[InlineData("deskbar://new/https%3A%2F%2Fgist.github.com%2Fo%2F1")]
[InlineData("deskbar://new/https%253A%252F%252Fgithub.com%252Fo%252Fr%252Fissues%252F1")] // double-encoded
[InlineData("deskbar://new/")]
public void Anything_but_a_github_issue_or_pull_request_is_refused(string link) // ThreadOf is None
[Fact] public void A_new_link_is_never_a_task_link() // TaskIdOf(NewApp(x)) is None, Is(...) false
[Fact] public void The_button_links_to_the_new_page_with_the_thread()
// Assert.Equal("[![Start a Deskbar task](https://deskbar.app/badge/start-task.svg)](https://deskbar.app/new#https://github.com/o/r/issues/3)", TaskLink.StartButton(new IssueLink("o","r",3)))
[Fact] public void NewApp_round_trips_through_ThreadOf()
```

- [ ] **Step 2:** Run `dotnet test tests/Deskbar.Core.Tests --filter FullyQualifiedName~TaskLinkTests`. Expected: the new tests fail (members missing).
- [ ] **Step 3:** Implement. Decode once only (a second decode is how the double-encoded case would sneak through).
- [ ] **Step 4:** Run the filter again. Expected: pass. Release build.
- [ ] **Step 5:** Commit `feat: the deskbar://new/ link names a GitHub issue or pull request`

### Task 3: Reading a thread, and the `deskbar:repo` helper

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskIssueBody.cs`, `src/Deskbar.Core/Tasks/ClaudeInbox.cs` (the repo it passes to `InboxPlacement.Place`), `src/Deskbar.Windows/Claude/GitHubCli.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueBodyTests.cs`, `ClaudeInboxTests.cs`

**Interfaces:**
- Produces in `TaskIssueBody`: `public static Maybe<string> CodeRepoOf(string body)` (the `deskbar:repo` value from the trailing hidden block only, lower case) and `public static Maybe<Guid> TaskIdOf(string body)` (the `deskbar:task` id, trailing block only). Both reuse the trailing-block reading `CarriesMarker` uses.
- `public static string PlacementRepo(IssueLink link, string body)` = `CodeRepoOf(body)` or `link.Owner/link.Repo`. `ClaudeInbox` uses it where it calls `Place`.
- Produces in GitHubCli: `public static Task<Result<ThreadFacts>> Thread(IssueLink link)` reading `repos/o/r/issues/n` (works for pull requests too) with jq for title, body, author login, author association, state, labels and assignees. `public sealed record ThreadFacts(string Title, string Body, string Author, string Association, bool Open, IReadOnlyList<string> Labels, IReadOnlyList<string> Assignees);` lives in Core (`src/Deskbar.Core/Tasks/TaskFromThread.cs`, created here, the class itself in Task 4).

- [ ] **Step 1: Failing tests:** `The_code_repository_comes_from_the_trailing_hidden_line`, `A_quoted_repo_marker_in_the_text_is_ignored`, `The_task_id_comes_from_the_trailing_hidden_line`, and in ClaudeInboxTests `A_companion_issue_is_placed_by_its_code_repository` (a thread in `o/site-tasks` whose body ends with `<!-- deskbar:repo o/site -->` lands in the `o/site` workspace).
- [ ] **Step 2:** Run with `--filter "FullyQualifiedName~TaskIssueBodyTests|FullyQualifiedName~ClaudeInboxTests"`. Expected: fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run again, pass. Release build.
- [ ] **Step 5:** Commit `feat: a companion issue is placed by the code repository its body names`

### Task 4: `task new-from`

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskFromThread.cs` (the class), `TaskItem.cs` (`Unclaimed`), `JsonTaskStore.cs`, `TaskBoard.cs`, `TaskService.cs`, `src/Deskbar.Core/Control/RemoteControl.Tasks.cs`, `ControlUsage.cs`, `src/Deskbar.App/App.TaskIssues.cs` (wiring)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskFromThreadTests.cs`, `JsonTaskStoreTests.cs`

**Interfaces:**
- Consumes: Task 2's `ThreadOf`, Task 3's `ThreadFacts`, `PlacementRepo`, `TaskIdOf`; `InboxPlacement.Place`, `InboxRules.TakenDescription`, `InboxRules.TakenLine`.
- Produces:
  - `TaskItem.Unclaimed : bool` (persisted only when true, read tolerantly like `Priority`).
  - `TaskService.TakeClicked(InboxThread thread, InboxPlace place, Maybe<Guid> relatedTo, bool unclaimed) : Result<TaskItem>`: as `TakeThread`, but the assignee is always `Assignee.Me` (a Claude assignee could be started by something else; the click starts nothing) and the line says the task came from a click.
  - `TaskService.Claimed(Guid id) : Result` clears `Unclaimed`.
  - `public sealed class TaskFromThread(TaskService tasks, Func<IssueLink, Task<Result<ThreadFacts>>> read, Func<Maybe<string>> login, Func<string, InboxPlace> place)` with `public Task<Result<Guid>> Open(IssueLink thread)`.
  - Control command `task new-from <url>` returns the task id and opens its page (as `task open` does). Usage text: `task new-from <github issue or pull request url>`.
- Rules for `Open`:
  1. A task holding the thread as Briefing or Picked (any status): open it, read nothing.
  2. Else read the thread. A failed read is a failure naming the thread and gh's first line; no task.
  3. Make the task with `TakeClicked`: title from the thread, place from `place(PlacementRepo(link, body))`, related to `TaskIdOf(body)` when that task is on this board.
  4. `unclaimed` = the thread has the label `claude` and is either an issue with no assignees or assigned to `login()` (case-insensitive).

- [ ] **Step 1: Failing tests** (fake read, TestScheduler not needed):
`A_thread_held_as_briefing_opens_that_task_and_reads_nothing`, `A_thread_held_as_picked_opens_that_task`, `A_new_thread_makes_one_task_assigned_to_me_and_starts_nothing`, `Clicking_twice_makes_one_task`, `A_failed_read_makes_no_task`, `A_thread_naming_a_task_on_this_board_is_related_to_it`, `An_unassigned_claude_issue_is_unclaimed`, `A_claude_thread_assigned_to_someone_else_is_not_unclaimed`, `An_unlabelled_thread_is_not_unclaimed`, and in JsonTaskStoreTests `Unclaimed_round_trips_and_is_left_out_when_false`.
- [ ] **Step 2:** Run the filter `TaskFromThreadTests|JsonTaskStoreTests`. Expected: fail.
- [ ] **Step 3:** Implement and wire (`GitHubCli.Thread`, the cached login the writer already learns or `GitHubCli` login call, `InboxPlacement.Place` with the inbox's homes and origin lookup as `App.Inbox.cs` passes them).
- [ ] **Step 4:** Run again, pass. Release build.
- [ ] **Step 5:** Commit `feat: task new-from makes or opens the task for a GitHub thread, starting nothing`

### Task 5: Unclaimed tasks and Start's claim

**Files:**
- Modify: `src/Deskbar.Core/Tasks/InboxRules.cs` (`Decide`), `ClaudeInbox.cs` (a public claim entry), `src/Deskbar.App/ClaudeTaskActions.cs` (`Start`), `src/Deskbar.App/App.Inbox.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/InboxRulesTests.cs`, `ClaudeInboxTests.cs`

**Interfaces:**
- `Decide`: when every holder of the thread is `Unclaimed`, return `InboxStep.Skip("a click-made task waits for Start")`.
- `ClaudeInbox.ClaimForStart(Guid taskId, IssueLink thread) : Task<ClaimOutcome>` runs the same look, self-assign (intake issues only), post and look-again steps as the inbox's own claim, without taking or starting. `public abstract record ClaimOutcome { Won; Lost(string Winner); Pending; Failed(string Why) }`.
- `ClaudeTaskActions.Start`: for a task with `Unclaimed`, await `ClaimForStart` on its Picked thread first. Won: `TaskService.Claimed`, then start as before. Lost: a Deskbar line "Not started: <winner>'s Claude took this thread first." and no start. Pending: a line "Claim posted; press Start again in a minute once GitHub shows it." Failed: a line naming why, no start.

- [ ] **Step 1: Failing tests:** `A_thread_held_only_by_an_unclaimed_task_is_skipped`, `A_thread_held_by_a_claimed_task_still_wakes`, `Claim_for_start_wins_when_this_pc_is_first`, `Claim_for_start_loses_to_an_earlier_claim_and_withdraws`, `Claim_for_start_on_an_intake_issue_assigns_this_login_first`, `Claim_for_start_never_takes_or_starts`.
- [ ] **Step 2:** Run `--filter "FullyQualifiedName~InboxRulesTests|FullyQualifiedName~ClaudeInboxTests"`. Expected: fail.
- [ ] **Step 3:** Implement; extract the shared claim steps in ClaudeInbox rather than copying them.
- [ ] **Step 4:** Run again, pass. Release build.
- [ ] **Step 5:** Commit `feat: a click-made task claims its thread when Start is pressed`

### Task 6: The button on issues and pull requests

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskIssueBody.cs` (`Build`), `TaskIssueWriter.cs` (create then edit), `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs` (`PullRequestsOpened`, `task pr`), create `src/Deskbar.Core/Tasks/PullRequestButtons.cs`, `src/Deskbar.Windows/Claude/GitHubCli.cs`, `src/Deskbar.App/App.TaskIssues.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueBodyTests.cs`, `TaskIssueWriterTests.cs`, `PullRequestButtonsTests.cs`

**Interfaces:**
- `BodyContext` gains `Maybe<IssueLink> Self`; `Build` puts `TaskLink.StartButton(self)` above the task link when known. Order: kept-by line, button, task link, sections, hidden lines.
- The writer: right after a successful Create and `AddIssue`, one Edit with `Self` set (two writes, both budgeted). Existing issues get the button through the normal hash-changed edit.
- `public sealed class PullRequestButtons(Func<IssueLink, Task<Result<string>>> readBody, Func<IssueLink, string, Task<Result>> editBody, IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null) : IDisposable` with `public void Recorded(IssueLink pullRequest, Maybe<IssueLink> taskIssue)`. It reads the body, skips a body whose first line is `<!-- deskbar:start -->`, else re-reads right before writing and writes `<!-- deskbar:start -->\n<button>` + (` · [Task issue](<issue url>)` when there is one) + `\n\n` + the body read the second time. One attempt; a failure is traced, never retried in a loop.
- `RemoteControl` gets an injected `Action<IssueLink, Guid>? pullRequestRecorded` called for each PR newly put on a task by the hook or `task pr`; the App passes the task's open Briefing issue along.
- GitHubCli: `ReadBody(IssueLink)` and `EditBody(IssueLink, string)` on the issues endpoint (pull requests included), body through the temp-file helper.

- [ ] **Step 1: Failing tests:** `The_issue_body_starts_with_its_own_button_once_known`, `A_new_issue_gets_its_button_in_the_edit_right_after_creation`, `A_pull_request_body_gets_the_button_and_keeps_the_text`, `A_body_already_carrying_the_button_is_left_alone`, `The_body_is_read_again_right_before_the_write`, `A_failed_edit_is_not_retried`, `The_task_issue_link_sits_beside_the_button_when_there_is_one`.
- [ ] **Step 2:** Run the filter `TaskIssueBodyTests|TaskIssueWriterTests|PullRequestButtonsTests`. Expected: fail.
- [ ] **Step 3:** Implement and wire.
- [ ] **Step 4:** Run again, pass. Release build.
- [ ] **Step 5:** Commit `feat: the Start a Deskbar task button atop task issues and recorded pull requests`

### Task 7: Briefing, skill, docs, and PR 1's parked minors

**Files:**
- Modify: `src/Deskbar.Core/Tasks/SessionBriefing.cs` (`ColleagueHint`), `src/Deskbar.App/ClaudeSkill.cs`, `README.md`, `docs/superpowers/notes/manual-test-script.md`, `src/Deskbar.Core/Tasks/TaskIssueWriter.cs`, `TaskIssueBody.cs`
- Test: `SessionBriefingTests.cs`, `TaskIssueWriterTests.cs`, `TaskIssueBodyTests.cs`

**Interfaces and rules:**
- `ColleagueHint`: for an open Picked thread on a task whose description carries a `deskbar:task` marker (`TaskIssueBody.TaskIdOf(description)`), the sentence says the thread is the briefing of a colleague's task and that questions go there as comments starting with `<!-- deskbar:executor -->` (the Picked marker, check `TaskIssues.OwnMarker`), where the owner's session is woken.
- Skill: one line beside "Ask a colleague's Claude": the button on an issue or pull request gives anyone their own task; it starts nothing.
- README tasks section and manual test script steps TB1 onwards (click own issue, click a colleague's issue, click twice, a crafted link refused, an intake issue claims on Start, the PR body button).
- PR 1 parked minors: the refusal line gets its own kind `"refused"`; Edit and SetState refusals (HTTP 403, 404, 410, archived) are remembered per repository for the run as Create's are; `Earlier` checks every Filed thread in the target, not the first; the look's reads are counted against the hourly budget; the Git Bash path pattern leaves a markdown link target (`](/d/readme.md)`) alone.

- [ ] **Step 1: Failing tests:** `A_picked_thread_from_a_task_issue_says_where_questions_go`, `A_refusal_line_is_not_swallowed_by_an_earlier_write_line`, `An_archived_repository_stops_edits_for_the_run`, `Every_filed_thread_in_the_target_is_checked_before_creating`, `Looking_for_an_earlier_issue_counts_against_the_budget`, `A_root_relative_markdown_link_survives_the_scrub`.
- [ ] **Step 2:** Run the filter `SessionBriefingTests|TaskIssueWriterTests|TaskIssueBodyTests`. Expected: fail.
- [ ] **Step 3:** Implement; write the docs.
- [ ] **Step 4:** Run again, pass. Release build.
- [ ] **Step 5:** Commit `feat: briefing and docs for the Start button; PR 1's parked writer fixes`

## After the merge

Once the release is installed: open one of the user's task issues and one PR on GitHub, check the button, click it (opens their own task), then step TB2 with a colleague when one is available.
