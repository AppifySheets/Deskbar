# A GitHub issue per task (PR 1 of 2) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

[Deskbar task 05f05836](https://deskbar.app/task#05f05836-cbc4-424a-ab57-0a0ece9416c1)

**Goal:** Every open task whose repository is switched on gets a GitHub issue that Deskbar keeps current as the task's
briefing, with a "Context and decisions" part the session writes through `task brief`.

**Architecture:** Pure rules in Core (which repository, whether it is on, the body text), a clock-driven writer in Core
(`TaskIssueWriter`, the same shape as `IssueWatchPoll` and `ClaudeInbox`) that calls gh through delegates, the gh calls
in `GitHubCli` (Deskbar.Windows), and the App wiring plus a Manage list of repositories with switches. The issue joins
the task as a new thread side, `Briefing`, which the comment watch and the inbox already know how to treat.

**Tech Stack:** C# / .NET 10, WPF, System.Reactive, CSharpFunctionalExtensions, xunit 2.9 with
Microsoft.Reactive.Testing, the `gh` CLI.

**Spec:** `docs/superpowers/specs/2026-12-10-task-issue-design.md`. PR 2 (the Start a Deskbar task button, the
`deskbar://new/` verb, the `deskbar:repo` placement helper) and the deskbar-site page get their own plan.

## Global Constraints

- Issues only ever go to PRIVATE repositories: a private code repository holds its own tasks' issues; a public one's go
  to `<owner>/<repo>-tasks`, created private.
- A repository is on only when switched on: repository switch, else owner switch, else default. Default: off for a
  public repository; on when the owner is the gh login or an organisation where the login is an admin; off otherwise.
- At most one issue created per minute for the whole board (the backfill and new tasks alike).
- Body edits: at most one per task every 10 minutes, and at most 60 GitHub writes per rolling hour for the whole board.
  Close, reopen and rename skip the 10 minutes but count against the 60.
- A task holding a thread as Picked gets no issue of its own.
- No chat, comments, machine names, local paths or local images in an issue body.
- `task brief` text: at most 4,000 characters.
- Builds: `dotnet build -c Release -warnaserror` before each push. Test suites run on CI; locally run only the filtered
  test of the task at hand (`dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~<Class>"`).
- No real people's names anywhere. Comments in code carry the reasoning (project style: long comments, the spec named).
- PR body gets a `## Release notes` section for users.

## Review Focus

1. Deskbar restarts: an unchanged body is not rewritten and an existing issue is not created again (the sync record is
   persisted on the task). Test in Task 6.
2. Someone reopens a done task's issue on GitHub: the writer must not close it again every minute; it acts only when the
   TASK's finished state changes from what it last synced. Test in Task 6.
3. gh missing or signed out: the writer does nothing and writes no task line per minute. Test in Task 6.
4. A task whose sessions moved between repositories: the newest session's repository wins. Test in Task 3.
5. A description with local images or longer than GitHub's 65,536-character body limit: images become their alt text and
   the body is cut to fit with a note. Test in Task 4.

---

### Task 1: The Briefing side, and asking on an issue

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskIssues.cs` (enum at :446, `OwnMarker` :140, `FromOtherSide` :157, claims :272,
  `Commented` :135 and its regexes)
- Modify: `src/Deskbar.Core/Tasks/TaskBoard.cs:329-332` (`AddIssue` start state)
- Modify: `src/Deskbar.Core/Tasks/InboxRules.cs:162` (holding sides)
- Modify: `src/Deskbar.Core/Tasks/JsonTaskStore.cs:486` and `:616` (side strings)
- Modify: `src/Deskbar.Core/Control/RemoteControl.Tasks.cs:600` (`SideWord`)
- Modify: `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs:445-467` (`PullRequestsOpened`)
- Modify: `src/Deskbar.App/TasksWindow.InboxPage.cs:753-756, 1092-1098`, `src/Deskbar.App/TaskDetailWindow.xaml.cs:839`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssuesTests.cs`, `InboxRulesTests.cs`, `JsonTaskStoreTests.cs`,
  `tests/Deskbar.Core.Tests/RemoteControlClaudeHookTests.cs`

**Interfaces:**
- Produces: `public enum IssueSide { Filed, Picked, Author, Asked, Briefing }` (appended last); store word `"briefing"`;
  `TaskIssues.Commented` now also returns issues (kind Issue) commented by `gh issue comment`.

- [ ] **Step 1: Write the failing tests**

```csharp
// TaskIssuesTests
[Fact] public void A_briefing_issue_answers_with_the_filed_marker() =>
    Assert.Equal(TaskIssues.BusinessMarker, TaskIssues.OwnMarker(IssueSide.Briefing));
[Fact] public void A_briefing_issue_counts_comments_like_a_filed_one() // same inputs through FromOtherSide for Filed and
    // Briefing (another login; own login unmarked not posted by the task; own login with own marker) give equal results
[Fact] public void Gh_issue_comment_records_the_issue() =>
    Assert.Equal([new IssueLink("o", "r", 7)], TaskIssues.Commented("gh issue comment 7 --repo o/r --body-file x",
        "https://github.com/o/r/issues/7#issuecomment-123"));
// InboxRulesTests
[Fact] public void An_open_task_holding_its_briefing_issue_is_woken() // board with task holding (o/r#7, Briefing),
    // thread o/r#7 assigned with the label -> InboxStep.Wake
// JsonTaskStoreTests
[Fact] public void A_briefing_issue_reads_back() // round trip keeps Side == Briefing; an unknown word still reads Filed
// RemoteControlClaudeHookTests
[Fact] public void Commenting_on_an_issue_records_it_as_asked()
[Fact] public void Commenting_on_the_task_s_own_briefing_issue_adds_nothing() // task already holds o/r#7 as Briefing
```

- [ ] **Step 2: Run them and see them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~TaskIssuesTests|FullyQualifiedName~InboxRulesTests|FullyQualifiedName~JsonTaskStoreTests|FullyQualifiedName~RemoteControlClaudeHookTests"`
Expected: FAIL (Briefing does not exist).

- [ ] **Step 3: Implement**

Briefing behaves as Filed everywhere a side is switched on (marker, `FromOtherSide`, claims shown as a line, `AddIssue`
starting with `LastComment 0` and no `Since`), and as a holder in `InboxRules.Decide` (`Author or Picked or Briefing`).
`Commented` gains an issue form: a `gh issue comment` command plus `.../issues/N#issuecomment-M` links in the output.
`PullRequestsOpened` records a commented issue or pull request as Asked only when the task holds no thread with that
`Key` in any side. Chip tooltip for Briefing: "This task's issue, kept by Deskbar". The task window lists Briefing with
Filed and Picked (`:839`).

- [ ] **Step 4: Run them and see them pass** (same command). Expected: PASS.

- [ ] **Step 5: Commit** `feat: a task's own GitHub issue is a thread side, and asking on an issue is recorded`

### Task 2: `task brief`

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskItem.cs` (new init property after `FiledBySession`, :548)
- Modify: `src/Deskbar.Core/Tasks/JsonTaskStore.cs` (DTO :144-308, `ToDto` :435, `FromDto` :539)
- Modify: `src/Deskbar.Core/Tasks/TaskBoard.cs` (next to `Describe`, :1559), `TaskService.cs` (next to `Describe`, :645)
- Modify: `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs:1360` (session verbs), `ControlArguments.cs:316`
  (`TextVerbs`), `ControlUsage.cs:264` (entry), `RemoteControl.Tasks.cs:781` (`task show`)
- Modify: `src/Deskbar.Core/Tasks/SessionBriefing.cs:840` (`LinkLine`) and `:736` (own task line)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskServiceTests.cs`, `JsonTaskStoreTests.cs`, `SessionBriefingTests.cs`,
  `RemoteControlClaudeHookTests.cs`

**Interfaces:**
- Produces: `public sealed record TaskBrief(string Text, DateTimeOffset At);`,
  `TaskItem.Brief : Maybe<TaskBrief>`, `TaskBoard.SetBrief(Guid id, string text, DateTimeOffset now) : Result<TaskBoard>`,
  `TaskService.SetBrief(Guid id, string text) : Result`, `public const int TaskBrief.MaxLength = 4000;`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void A_brief_replaces_the_last_one() // SetBrief "a" then "b": Brief.Value.Text == "b", At == now
[Fact] public void A_brief_over_4000_characters_is_refused() // Result.IsFailure, message names 4,000 and the length
[Fact] public void An_empty_brief_is_refused()
[Fact] public void A_brief_reads_back() // JsonTaskStore round trip
[Fact] public void The_session_sets_its_brief_from_stdin() // "task brief - --session s" with text -> task.Brief.Text
[Fact] public void The_briefing_asks_for_a_brief_and_names_the_issue() // Start(...) text contains "task brief", and
    // when the task holds a Briefing issue its Url
```

- [ ] **Step 2: Run and see them fail.** Filter: `TaskServiceTests|JsonTaskStoreTests|SessionBriefingTests|RemoteControlClaudeHookTests`.

- [ ] **Step 3: Implement.** The briefing sentence, appended to `LinkLine`: "After a decision or a finding another
  session would need to pick this work up, rewrite your task's context with `deskbar.cmd task brief - --session <id>`
  (a short current summary, not a log). Deskbar puts it into your task's GitHub issue{, <url>} for colleagues and other
  sessions to read." `task show` gains `brief` (text or null). Usage entry:
  `new("task", "brief <markdown>|- --session <session>", "replace your task's context and decisions, shown in its\n      GitHub issue; at most 4,000 characters")`.

- [ ] **Step 4: Run and see them pass.**

- [ ] **Step 5: Commit** `feat: task brief, the session's context for the task's issue`

### Task 3: Which repository, and whether it is on

**Files:**
- Create: `src/Deskbar.Core/Tasks/TaskIssueRepos.cs`
- Modify: `src/Deskbar.Core/Persistence/AppState.cs:416` (new state next to `TeamIntakeRepos`)
- Create: `src/Deskbar.Core/WorkspaceManager.TaskIssues.cs` (setter, the pattern of `WorkspaceManager.Inbox.cs:16-28`)
- Modify: `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs` (a `task-issues` command beside `IntakeCommand`,
  :1684), `ControlUsage.cs` (entry beside `intake`, :563)
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueReposTests.cs`, `RemoteControlClaudeHookTests.cs`

**Interfaces:**
- Produces:
  - `public enum RepoKind { Missing, Private, Public }`
  - `public sealed record IssueRepoSwitches(IReadOnlyDictionary<string, bool> Owners, IReadOnlyDictionary<string, bool> Repos) { public static readonly IssueRepoSwitches None; }` (keys lower case; `AppState.TaskIssueSwitches`, default `None`)
  - `static Maybe<string> TaskIssueRepos.RepoOf(TaskItem task, Func<string, Maybe<string>> originOf)`: sessions newest
    `Joined` first, the first folder with a GitHub origin, lower case `owner/repo`
  - `static bool TaskIssueRepos.IsOn(string repo, RepoKind kind, IssueRepoSwitches switches, Func<string, bool> ownerIsMine)`
  - `static string TaskIssueRepos.Target(string repo, RepoKind kind)`: `repo` when Private, `repo + "-tasks"` when Public
  - `static bool TaskIssueRepos.Wants(TaskItem task)`: no Briefing thread, no Picked thread, `Status` not Done/Closed
  - `Result WorkspaceManager.SetTaskIssueSwitch(string ownerOrRepo, Maybe<bool> on)` (None clears it)
  - Control: `task-issues` lists switches; `task-issues on|off|clear <owner>|<owner/repo>`

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void The_newest_session_names_the_repository() // sessions in o/a (older) and o/b (newer) -> "o/b"
[Fact] public void A_task_without_a_github_folder_has_no_repository()
[Fact] public void A_public_repository_starts_off_even_for_my_own_owner()
[Fact] public void My_own_owner_starts_on_and_others_start_off()
[Fact] public void A_repository_switch_beats_its_owner_switch() // owner off, repo on -> on; owner on, repo off -> off
[Fact] public void A_public_repository_targets_its_tasks_companion() => Assert.Equal("o/r-tasks", TaskIssueRepos.Target("o/r", RepoKind.Public));
[Fact] public void A_picked_up_task_wants_no_issue_of_its_own()
[Fact] public void Task_issues_on_and_clear_change_the_switches() // control command round trip, list shows both maps
```

- [ ] **Step 2: Run and see them fail.** Filter: `TaskIssueReposTests|RemoteControlClaudeHookTests`.
- [ ] **Step 3: Implement** the signatures above.
- [ ] **Step 4: Run and see them pass.**
- [ ] **Step 5: Commit** `feat: which repository a task's issue goes to, and the switches`

### Task 4: The issue body

**Files:**
- Create: `src/Deskbar.Core/Tasks/TaskIssueBody.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueBodyTests.cs`

**Interfaces:**
- Consumes: `TaskItem.Brief` (Task 2), `IssueSide.Briefing` (Task 1).
- Produces:
  - `public sealed record BodyContext(string Login, Maybe<string> CodeRepo, Func<Guid, Maybe<IssueLink>> BriefingOf);`
  - `static string TaskIssueBody.Render(TaskItem task, TaskBoard board, BodyContext context)`
  - `static string TaskIssueBody.Hash(string body)`: SHA-256 of the UTF-8 body, first 16 hex characters, lower case
  - `public const int TaskIssueBody.MaxBody = 65000;`

The body, in this order: the line `_Kept by Deskbar from the task. Edits made here are overwritten; ask in the comments._`;
the task link (`TaskLink.Markdown`); `## Brief` with the description, every markdown image `![alt](path)` replaced by
its alt text; `## Context and decisions` with the brief and `_<at, yyyy-MM-dd HH:mm UTC>_`, or `No context yet.`;
`## State` with status and status line, the open question, each pull request as a link with its state, deployed versions,
parent, subtasks and related tasks (a link to their Briefing issue through `BriefingOf`, else `task <short id>: <title>`),
and `Owner: @<login>`; then `<!-- deskbar:task <id> -->` and, when `CodeRepo` has a value, `<!-- deskbar:repo <repo> -->`.
A body over `MaxBody` cuts the Brief section and ends it with `_Cut to fit GitHub's limit; the full text is on the task._`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void The_body_carries_the_hidden_task_line()
[Fact] public void A_companion_body_names_the_code_repository() // CodeRepo "o/r" -> "<!-- deskbar:repo o/r -->"
[Fact] public void Local_images_become_their_alt_text() // "![shot](C:\\x\\a.png)" -> "shot", no "C:\\"
[Fact] public void No_comment_of_the_task_reaches_the_body() // a TaskComment's text is absent
[Fact] public void An_empty_brief_says_no_context_yet()
[Fact] public void A_related_task_with_an_issue_is_a_link() // BriefingOf returns o/r#9 -> its Url in the body
[Fact] public void A_huge_description_is_cut_to_fit() // 100,000 chars -> Render(...).Length <= MaxBody, note present
[Fact] public void The_hash_changes_with_the_body_only()
```

- [ ] **Step 2: Run and see them fail.** Filter: `TaskIssueBodyTests`.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run and see them pass.**
- [ ] **Step 5: Commit** `feat: the task issue's body`

### Task 5: The gh calls that write

**Files:**
- Modify: `src/Deskbar.Windows/Claude/GitHubCli.cs` (beside `PostComment`, :192; same `Find()`/`ClaudeCli.Run` form,
  bodies through a temp file as `PostComment` does)

**Interfaces:**
- Produces (all `public static`):
  - `Task<Result<RepoKind>> Visibility(string repo)`: `gh api repos/<repo> --jq .private`; a 404 is `Missing`
  - `Task<Result<IReadOnlyList<string>>> CreateCompanion(string companion, string from)`: `gh repo create <companion>
    --private --description "Task briefings for <from>, kept by Deskbar"`, then each team of `repos/<from>/teams` gets
    pull on it (`PUT orgs/<org>/teams/<slug>/repos/<companion>`), each direct collaborator of `<from>` gets pull
    (`PUT repos/<companion>/collaborators/<login>`); the list is the grants that failed (they do not fail the call)
  - `Task<Result<IssueLink>> CreateIssue(string repo, string title, string body)`: `POST repos/<repo>/issues`
  - `Task<Result> EditIssue(IssueLink link, string title, string body)`: `PATCH repos/<o>/<r>/issues/<n>`
  - `Task<Result> SetIssueState(IssueLink link, bool closed, bool completed)`: `state` closed/open,
    `state_reason` completed or not_planned
  - `Task<Result<IReadOnlySet<string>>> AdminOrgs()`: `gh api user/memberships/orgs --paginate --jq` the orgs whose
    `role` is `admin`, lower case

- [ ] **Step 1: Implement.** No unit tests: these only run gh, like the existing calls in this file.
- [ ] **Step 2: Build.** Run `dotnet build src/Deskbar.Windows -c Release -warnaserror`. Expected: success.
- [ ] **Step 3: Commit** `feat: gh calls that create and edit a task's issue`

### Task 6: The writer

**Files:**
- Create: `src/Deskbar.Core/Tasks/TaskIssueWriter.cs`
- Modify: `src/Deskbar.Core/Tasks/TaskItem.cs`, `JsonTaskStore.cs`, `TaskBoard.cs`, `TaskService.cs` (the sync record)
- Create: `src/Deskbar.App/App.TaskIssues.cs` (wiring, the pattern of `App.Inbox.cs:32-52`); call it from
  `App.xaml.cs:2830` beside `StartClaudeInbox`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskIssueWriterTests.cs`

**Interfaces:**
- Consumes: Tasks 1 to 5.
- Produces:
  - `public sealed record BriefingSync(string Hash, string Title, bool Finished, DateTimeOffset At);`,
    `TaskItem.BriefingSync : Maybe<BriefingSync>` (persisted like `Brief`)
  - `TaskService.BriefingWritten(Guid id, BriefingSync sync) : Result` (no `UpdatedAt` bump, no thread line)
  - `TaskService.Note(...)` as it exists, for the one failure line per task per run
  - `public sealed record TaskIssuePorts(Func<Task<Result<string>>> Login, Func<Task<Result<IReadOnlySet<string>>>> AdminOrgs, Func<string, Task<Result<RepoKind>>> Visibility, Func<string, string, Task<Result<IReadOnlyList<string>>>> CreateCompanion, Func<string, string, string, Task<Result<IssueLink>>> Create, Func<IssueLink, string, string, Task<Result>> Edit, Func<IssueLink, bool, bool, Task<Result>> SetState);`
  - `public sealed class TaskIssueWriter(TaskService tasks, TaskIssuePorts gh, Func<string, Maybe<string>> originOf, Func<IssueRepoSwitches> switches, IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<bool>? enabled = null) : IDisposable`,
    `public static readonly TimeSpan Every = TimeSpan.FromMinutes(1)`, `EditGap = 10 minutes`, `HourlyWrites = 60`

Each tick (skipped while the last is out, or `enabled` is false, or login fails): learn login and admin orgs once per
run (a failure is retried next tick); for tasks in a repository that is on (visibility asked once per repository per run):
1. Finished changed (Done or Closed versus `BriefingSync.Finished`): `SetState` (completed when Done), then sync.
2. Title changed versus `BriefingSync.Title`, or the rendered hash differs and `EditGap` has passed since `At`: `Edit`,
   then sync. Oldest `At` first.
3. At most one creation: the oldest-created open task that `Wants` an issue: for a public repository, create the
   companion when `Visibility(companion)` is `Missing` (a failed creation is remembered for the run and gives the task
   one line "No GitHub issue: could not create <companion>: <error>"; failed grants give one line naming them), then
   `Create`, `AddIssue(Briefing)`, sync.
Every write counts against `HourlyWrites` over the last 60 minutes; a write held by it waits for the next tick.

- [ ] **Step 1: Write the failing tests** (fake ports recording calls, `TestScheduler`, as in `ClaudeInboxTests.cs:100-160`)

```csharp
[Fact] public void An_open_task_in_my_private_repository_gets_one_issue()
[Fact] public void Two_tasks_get_their_issues_a_minute_apart()
[Fact] public void A_switched_off_repository_gets_nothing()
[Fact] public void A_public_repository_gets_its_companion_once_then_the_issue_there()
[Fact] public void A_failed_companion_says_so_once_and_is_not_retried()
[Fact] public void An_unchanged_body_is_not_written_again_after_a_restart() // new writer over a board with BriefingSync
[Fact] public void A_changed_body_waits_ten_minutes_since_the_last_write()
[Fact] public void A_rename_goes_out_at_once()
[Fact] public void Done_closes_the_issue_as_completed_and_closed_as_not_planned()
[Fact] public void An_issue_reopened_on_github_is_left_open_while_the_task_stays_done()
[Fact] public void Sixty_writes_an_hour_is_the_ceiling()
[Fact] public void Without_gh_nothing_is_called_and_no_line_is_written()
```

- [ ] **Step 2: Run and see them fail.** Filter: `TaskIssueWriterTests`.
- [ ] **Step 3: Implement** the writer, the sync record and `App.TaskIssues.cs` (`GitHubCli` method groups,
  `GitOrigin.OfFolder`, `() => manager.State.TaskIssueSwitches`, the UI scheduler and `enabled: () =>
  manager.State.ClaudeTasksInEffect`, trace as `IssueWatchPoll` has it at `App.xaml.cs:2821-2826`).
- [ ] **Step 4: Run and see them pass.** Then `dotnet build Deskbar.sln -c Release -warnaserror`.
- [ ] **Step 5: Commit** `feat: Deskbar opens and keeps each task's GitHub issue`

### Task 7: Manage, the task page, docs

**Files:**
- Modify: `src/Deskbar.App/ManageWindow.xaml:221-231` (a "Task issues on GitHub" block after team intake) and create
  `src/Deskbar.App/ManageWindow.TaskIssues.cs` (the pattern of `ManageWindow.Intake.cs`)
- Modify: `src/Deskbar.App/TaskDetailWindow.xaml(.cs)` (the brief under the description, read only, with its time)
- Modify: `src/Deskbar.App/ClaudeSkill.cs` (the skill text: `task brief`, and "to ask about another task's work, comment
  on its issue"), `README.md` (tasks section), `docs/superpowers/notes/manual-test-script.md` (steps TI1 onwards)
- Test: `tests/Deskbar.Windows.Tests/ClaudeSkillTests.cs` if the skill text is asserted there

Manage lists the repositories the board's tasks use (`TaskIssueRepos.RepoOf` over open tasks, distinct), grouped by
owner: one checkbox per owner and one per repository, each showing its effective state; ticking writes the switch
through `SetTaskIssueSwitch`; a public repository's row says "issues go to <repo>-tasks (private)".

- [ ] **Step 1: Implement.**
- [ ] **Step 2: Build** `dotnet build Deskbar.sln -c Release -warnaserror`. Expected: success.
- [ ] **Step 3: Commit** `feat: task issue switches in Manage, the brief on the task page, docs`

## After the merge

Once the release is installed on Petre's PC, the session switches on the owners he named:
`deskbar.cmd task-issues on gepha-geo` and `deskbar.cmd task-issues on EuroCreditDigital` (AppifySheets and his login
are on by default; AppifySheets/Deskbar is public and stays off).
