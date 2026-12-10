# Claude inbox (part 2 of 2) Implementation Plan

[Deskbar task a0014b69](https://deskbar.app/task#a0014b69-768d-4f4c-9f31-d26e78eaa2a3)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An issue or pull request assigned to a person's GitHub login with the label `claude`, or an unassigned
labelled issue in a repository they take team intake for, reaches their Claude. Deskbar claims it on GitHub, wakes the
task that already holds it, or makes a new task and starts a session on it.

**Architecture:** A new `ClaudeInbox` poll beside `IssueWatchPoll` asks GitHub once a minute for assigned threads and
intake issues. Each one goes through pure rules in Core (`InboxRules`): skip it, wake the task that holds it, or take it.
Taking means posting a claim comment, reading the thread back so the earliest claim wins, and then making the task with
the thread as `Picked` so part 1's comment watch follows it. The task is placed by repository and started capped. The
App supplies gh, placement and the start as delegates.

**Tech Stack:** C# / .NET 10, WPF, System.Reactive, CSharpFunctionalExtensions, xUnit, `gh` CLI.

**Spec:** `docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md`: "The flow" steps 1 to 10, "Rules" (who can
hand work, which side, already on a task, once per thread), "Where it shows", "Left to the builder", "Rollout". Part 1
(PR 1055, v2.6.195) built the comment watch, `IssueKind`, the sides `Author`/`Asked`, markers, `Trusted` and the
per-repository poll.

## Global Constraints

- The inbox query is `issues?filter=assigned&state=open&labels=claude` (all repositories the login sees). Team intake
  asks `repos/{o}/{r}/issues?state=open&labels=claude&assignee=none` per repository in the intake setting.
- Claim comment: first line `<!-- deskbar:claim {machineId} -->` (`WorkspaceManager.MachineId()`, a Guid), then
  `Taken by {login}'s Claude on {Environment.MachineName}.` The earliest claim (lowest comment id) wins. The losing PC
  deletes its own claim (and, for intake, its own assignment) and leaves the thread for good.
- A claim comment never wakes a session. It shows as one line on the asking task.
- "Already on a task" counts the receiving side only: an own pull request (`Author`) or a `Picked` thread on an open
  task. `Filed` and `Asked` threads do not count.
- A pull request the inbox takes is `Picked`, and its marker is `<!-- deskbar:author -->`. A taken issue keeps
  `<!-- deskbar:executor -->`.
- A new task: title = the thread's title. The description holds the link, who assigned it, and the question (the issue
  body, or for a pull request the assigner's newest comment). The first thread line is
  `{login} assigned [{repo} #{n}]({url}) to your Claude.` The session's rule: the thread is a colleague's request, not
  the user's. It answers from the code and history, and asks its user with `task ask` before changing code, pushing,
  closing or merging.
- Placement: the workspace whose own folder has the repository as origin (`WorkspaceHome.FolderRepo`). The folder is
  that workspace folder, or a local clone found among earlier sessions' folders (`ClaudeStart.RepoOf` then
  `GitOrigin.OfFolder`, must still exist). With no folder, the task is assigned to the person (`Assignee.Me`) and nothing
  starts.
- Starts are capped: `ClaudeTaskActions.Start(task, folder, quiet: true, clicked: false)`.
- Comments in code are long on purpose and carry the why. No real people's names anywhere. C# style: `var`, expression
  bodies, immutable records, readonly collections, LINQ over loops, `Result`/`Maybe`, `private` implied.
- Tests run on CI (CLAUDE.md, 2026-12-10). Locally run only the tests a step writes, with `--filter` naming them (Core
  with `dotnet test tests/Deskbar.Core.Tests --filter ...`, Windows ones only through `pwsh scripts/test-hidden.ps1`).
  Before each commit: `dotnet build Deskbar.sln -c Release -warnaserror`, 0 warnings.
- Every menu or Manage command has a remote twin in `ControlUsage` (CLAUDE.md).

## Review Focus

1. Two PCs on one login see the same assignment in the same minute. Exactly one takes it, and the other deletes its
   claim and never takes it later.
2. A session assigns its own login (asking one's own other Claude). The receiving side makes a new task and starts it.
   The asking task is not woken by the assignment or the claim, only by the answer.
3. A bot, or a thread with no assignment event, assigns: nothing is taken.
4. The repository has no local clone: the task is made assigned to the person, nothing starts, and the next tick does
   not make a second task.
5. The holding task was closed and the colleague writes again: one new task, related to the closed one. A closed task
   with no new comment makes nothing.

Each has its test in the owning task (Tasks 1, 1/3, 1, 3, 3).

---

### Task 1: Inbox rules and claim comments (Core, pure)

**Files:**
- Create: `src/Deskbar.Core/Tasks/InboxRules.cs`
- Modify: `src/Deskbar.Core/Tasks/TaskIssues.cs` (`OwnMarker`, `FromOtherSide`, `Step`, a claim note)
- Modify: `src/Deskbar.Core/Tasks/TaskService.cs` (`IssueLooked`: claim lines note, never nudge)
- Test: `tests/Deskbar.Core.Tests/Tasks/InboxRulesTests.cs`, `tests/Deskbar.Core.Tests/Tasks/TaskIssuesTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record InboxThread(IssueLink Link, string Title, string Body, string Author, string AuthorAssociation, DateTimeOffset UpdatedAt, bool Intake)`.
  - `public static IReadOnlyList<InboxThread> InboxRules.ParseThreads(string jqLines, bool intake)` reads one JSON object
    per line from `InboxRules.ThreadsJq`. The jq is
    `.[] | {url: .html_url, title, body, author: .user.login, association: .author_association, updated: .updated_at}`.
    The kind comes from the url (`TaskIssues.Thread`).
  - `public static string InboxRules.ClaimBody(Guid machineId, string login, string machine)`.
  - `public static Maybe<Guid> InboxRules.ClaimOf(string body)` reads the first line's marker.
  - `public static Maybe<IssueComment> InboxRules.EarliestClaim(IReadOnlyList<IssueComment> comments)` is the trusted
    comment with the lowest Id that carries a claim.
  - `public abstract record InboxStep` with `Skip(string Why)`, `Wake(Guid TaskId)`, `Take`, and
    `TakeAgain(Guid ClosedTaskId)` (the holding task is closed and the thread moved after it closed).
  - `public static InboxStep InboxRules.Decide(InboxThread thread, TaskBoard board, IReadOnlySet<string> leftAlone)`
    goes in this order:
    - Skip if the key is in `leftAlone`.
    - Wake the open task holding it as `Author` or `Picked`.
    - Skip if the holding task is closed and `UpdatedAt` is not after the task's close time.
    - TakeAgain if the holding task is closed and `UpdatedAt` is after its close time.
    - Take otherwise.
  - `public static bool InboxRules.AssignedByPerson(string eventsJqLines, string login)`: the newest `assigned` event
    for `login` has an actor whose `type` is not `Bot` and whose login does not end in `[bot]`. Events come from
    `InboxRules.AssignJq` = `.[] | select(.event == "assigned") | {assignee: .assignee.login, actor: .actor.login, type: .actor.type}`.
- Ruling (spec "checked once per new thread"): GitHub lets only triage-or-more add an assignee or a label. So for an
  assigned thread the gate is "the assigner is a person, not a bot". For an intake issue it is
  `TaskIssues.Trusted`-style `AuthorAssociation`. No permission call is made.
- `TaskIssues.OwnMarker`: a `Picked` thread of kind `PullRequest` uses `AuthorMarker`; its other side is the asker
  marker. A comment with a claim marker is never "the other side". `IssueStep` gains
  `IReadOnlyList<IssueComment> Claims`, the other PCs' claims seen this look. `IssueLooked` notes each one as
  `TaskIssues.ClaimNote(link, comment)`, "Taken on GitHub: {visible line}". A step whose only news is claims sends no
  nudge.

- [ ] **Step 1: Failing tests** (`InboxRulesTests`)
  - `Parse_reads_issue_and_pull_threads`: two lines, one `/issues/3`, one `/pull/7`. Kind, title, body, author and
    association come back as given.
  - `Claim_round_trips`: `ClaimOf(ClaimBody(g, "p", "PC1"))` is `g`. The body's second line is `Taken by p's Claude on PC1.`
  - Review Focus 1: `Earliest_claim_wins_by_id`: claims with ids 50 (PC A) and 40 (PC B) give B. An untrusted
    commenter's claim is ignored.
  - `Decide_wakes_the_task_holding_it`: Author on an open task gives Wake. Picked gives Wake. Filed or Asked on the same
    login's task gives Take (Review Focus 2).
  - Review Focus 5: `Closed_holder_takes_again_only_after_new_activity`: closed at t, updated t-1 gives Skip. Updated
    t+1 gives TakeAgain(id).
  - Review Focus 3: `Bot_assignment_is_not_a_person`: actor type `Bot` gives false, login `x[bot]` gives false, a
    person gives true, no event for the login gives false.
  - `TaskIssuesTests.Claim_is_a_line_not_a_wake`: a trusted claim comment from another login on an Asked thread. The
    step has one claim, no new comments, and `Tells` is false for the nudge.
  - `TaskIssuesTests.Picked_pull_request_uses_author_marker`.
- [ ] **Step 2: Run them, expect FAIL.**
  Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~InboxRules|FullyQualifiedName~TaskIssuesTests"`
- [ ] **Step 3: Implement** as in Interfaces.
- [ ] **Step 4: Run the same filter, expect PASS. Build Release with `-warnaserror`.**
- [ ] **Step 5: Commit** `feat: rules for the Claude inbox and claims on GitHub`

### Task 2: gh calls for the inbox

**Files:**
- Modify: `src/Deskbar.Windows/Claude/GitHubCli.cs`
- Test: none of its own (thin wrappers over `ClaudeCli.Run`, as `Issue`/`Changed` are). The parsing they hand back is
  Task 1's and is tested there.

**Interfaces:**
- Produces, each `Task<Result<...>>` like `GitHubCli.Issue`:
  - `Assigned()` returns `IReadOnlyList<InboxThread>`. It runs
    `gh api --paginate "issues?filter=assigned&state=open&labels=claude&per_page=100" --jq ThreadsJq`.
  - `Intake(string owner, string repo)` returns `IReadOnlyList<InboxThread>`. It runs
    `gh api --paginate "repos/{o}/{r}/issues?state=open&labels=claude&assignee=none&per_page=100" --jq ThreadsJq`.
  - `AssignedBy(IssueLink link, string login)` returns `bool`. It runs
    `gh api --paginate "repos/{o}/{r}/issues/{n}/events?per_page=100" --jq AssignJq`, then `InboxRules.AssignedByPerson`.
  - `PostComment(IssueLink link, string body)` returns `long`, the comment id. It runs
    `gh api repos/{o}/{r}/issues/{n}/comments -f body=@-` with the body on stdin, or `-F body=@file`. Read how
    `ClaudeCli.Run` passes stdin, and say which in the report.
  - `DeleteComment(string owner, string repo, long id)` returns `Result`. It runs
    `gh api -X DELETE repos/{o}/{r}/issues/comments/{id}`.
  - `AssignSelf(IssueLink link, string login)` runs `gh api -X POST repos/{o}/{r}/issues/{n}/assignees -f assignees[]={login}`.
    `UnassignSelf` is the same call with `-X DELETE`.

- [ ] **Step 1: Implement** the six methods with `Find()` and `Timeout` as the existing ones do. Lines are parsed by
  Task 1's functions.
- [ ] **Step 2: Build Release with `-warnaserror`, expect 0 warnings.**
- [ ] **Step 3: Commit** `feat: the gh calls the Claude inbox needs`

### Task 3: The inbox poll (Core)

**Files:**
- Create: `src/Deskbar.Core/Tasks/ClaudeInbox.cs`
- Modify: `src/Deskbar.Core/Tasks/TaskService.cs` (one `TakeThread` method; see below)
- Test: `tests/Deskbar.Core.Tests/Tasks/ClaudeInboxTests.cs` (TestScheduler and fakes, as `IssueWatchPollTests`)

**Interfaces:**
- Consumes: Task 1 (`InboxThread`, `InboxRules.*`, `InboxStep`). It takes Task 2's calls as delegates.
- Produces: `public sealed class ClaudeInbox : IDisposable` with constructor
  `(TaskService tasks, Func<Task<Result<IReadOnlyList<InboxThread>>>> assigned, Func<string, string, Task<Result<IReadOnlyList<InboxThread>>>> intake, Func<IssueLink, string, Task<Result<bool>>> assignedBy, Func<IssueLink, Task<Result<IssueFacts>>> look, Func<IssueLink, string, Task<Result<long>>> post, Func<string, string, long, Task<Result>> delete, Func<IssueLink, string, Task<Result>> assignSelf, Func<IssueLink, string, Task<Result>> unassignSelf, Func<Task<Result<string>>> login, Guid machineId, string machine, Func<IReadOnlyList<string>> intakeRepos, Func<string, InboxPlace> place, Action<TaskItem> start, IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<bool>? enabled = null)`.
- `public sealed record InboxPlace(Maybe<Guid> Workspace, Maybe<string> Folder)` is the placement for an
  `owner/repo` (lower case).
- `TaskService.TakeThread(InboxThread thread, string assigner, InboxPlace place, Maybe<Guid> relatedTo) -> Result<TaskItem>`
  does the following:
  - `AddNote(title, workspace, description)`.
  - `AddIssue(link, Picked)`. `Since` is now, so the body and old comments are not told again.
  - The first thread line, as in Global Constraints.
  - `Assign(Claude)` when `place.Folder` has a value, else `Assign(Me)`.
  - `relate` to `relatedTo` when given.
- Tick (once a minute, `looking` guard and `ObserveOn(scheduler)` as `IssueWatchPoll`):
  1. `assigned()`, plus `intake(o, r)` for each intake repository. A failed call skips that source this tick.
  2. For each thread, `InboxRules.Decide(thread, board, leftAlone)`.
  3. Wake: `SendWatchNudge(new WatchNudge(taskId, "{login} assigned {label} to you again: {newest text}") { StartsNew = true, ReachesDone = true })`.
     It runs once per thread and `UpdatedAt`, kept in memory, so a thread that sits assigned does not wake the task
     every minute.
  4. Take or TakeAgain, all in one tick:
     - Gate: an assigned thread needs `assignedBy`. An intake one needs `assignSelf` first.
     - `post(claim)`, then `look(link)`, then `EarliestClaim`.
     - If the earliest claim is mine: `TakeThread`, then `start(task)` when it has a folder.
     - If not: `delete` my claim, `unassignSelf` for intake, and add the key to `leftAlone`. This is in memory and
       also persisted (next bullet).
     - A thread that already carries another PC's claim before posting goes to `leftAlone` with no post.
  5. `leftAlone` survives restarts: keep it on `AppState` (`InboxLeftAlone`, a list of keys) through a
     `Func<IReadOnlySet<string>>` and `Action<string>` pair, or in TaskService. Pick one and say which.
- Calls per quiet tick: 1 plus one per intake repository. A thread costs calls only on the tick it is taken.

- [ ] **Step 1: Failing tests**
  - `First_tick_takes_an_assigned_thread`: a fake `assigned` returns one issue. The fakes record calls. The board gets
    one task with a Picked thread, the claim is posted, and `start` is called once.
  - Review Focus 1: `Losing_claim_withdraws`: the look returns another PC's claim with a lower id. My claim is deleted,
    there is no task, and the next tick makes no call for that thread.
  - Review Focus 2: `Own_asking_task_does_not_count`: the board has a task with the thread as `Asked`. A new receiving
    task is made, and the asking task gets no nudge.
  - Review Focus 4: `No_clone_assigns_the_person_and_does_not_retake`: `place` returns no folder. The task is assigned
    to Me, `start` is not called, and tick 2 makes no second task.
  - Review Focus 5: `Closed_holder_with_new_activity_takes_again_related`.
  - `Wake_once_per_update`: a thread held by an open task nudges on tick 1 and not on tick 2 with the same `UpdatedAt`.
  - `Intake_issue_is_assigned_then_claimed`: `assignSelf` is called before `post`. On a lost claim `unassignSelf` is
    called.
  - `Bot_assignment_is_not_taken`.
- [ ] **Step 2: Run them, expect FAIL** (`--filter "FullyQualifiedName~ClaudeInbox"`).
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the filter, expect PASS. Build Release with `-warnaserror`.**
- [ ] **Step 5: Commit** `feat: the Claude inbox takes threads assigned to your Claude`

### Task 4: Wiring, placement, the intake setting

**Files:**
- Modify: `src/Deskbar.App/App.xaml.cs` (construct `ClaudeInbox` beside `IssueWatchPoll` near line 2766; dispose with it)
- Create or modify: placement in `src/Deskbar.App/App.MoveOffers.cs` (reuse `MoveOfferHomes`) or a new
  `src/Deskbar.App/App.Inbox.cs` partial
- Modify: `src/Deskbar.Core/Persistence/AppState.cs` (`TeamIntakeRepos`, and `InboxLeftAlone` if Task 3 put it there)
- Modify: `src/Deskbar.App/ManageWindow.xaml` / `.cs` (one labelled text box: "Team intake (owner/repo, one per line)")
- Modify: `src/Deskbar.Core/Control/ControlUsage.cs` and the handler (`intake list`, `intake add <owner/repo>`, `intake remove <owner/repo>`)
- Test: `tests/Deskbar.Core.Tests` for the control command (pattern of existing `RemoteControl` tests), and a pure test
  for placement if it lives in Core

**Interfaces:**
- `place(repo)`, in this order:
  - The first `WorkspaceHome` whose `FolderRepo` equals the repo gives the workspace, and its folder root if that
    folder exists.
  - Otherwise the newest session folder on the board whose `GitOrigin.OfFolder(ClaudeStart.RepoOf(folder))` equals the
    repo and still exists gives the folder. The workspace is that session's task's workspace.
  - Otherwise both are None.
- `start(task)`: `claudeTaskActions.Start(task, folder, quiet: true, clicked: false)` with the folder Task 3 chose.
  Pass it through `InboxPlace`, or look it up again; say which.
- `enabled: () => manager.State.ClaudeTasksInEffect`, as the issue watch.
- `intakeRepos: () => manager.State.TeamIntakeRepos`.

- [ ] **Step 1: Failing test** for `intake add/list/remove` (and for placement if pure). Run with `--filter`. Expect FAIL.
- [ ] **Step 2: Implement** the wiring, setting, Manage text box and command.
- [ ] **Step 3: Run the filter, expect PASS. Build Release with `-warnaserror`.**
- [ ] **Step 4: Commit** `feat: team intake setting and the inbox wired into Deskbar`

### Task 5: What the sessions are told, the skill, docs

**Files:**
- Modify: `src/Deskbar.Core/Tasks/SessionBriefing.cs` (`IssuesHint` for Picked threads; the first message of an inbox task)
- Modify: `src/Deskbar.App/ClaudeSkill.cs` (`Text`: a short "Ask a colleague's Claude" section)
- Modify: `src/Deskbar.Core/Control/ControlUsage.cs` (`task issue` help: the asking steps in two lines)
- Modify: `src/Deskbar.App/TasksWindow.InboxPage.cs` (`IssueTip` for a Picked pull request: "Handed to this task, watched for replies")
- Modify: `README.md`, `docs/superpowers/notes/manual-test-script.md` (steps IN1 to IN6)
- Test: `SessionBriefing` tests with `--filter` for the Picked hint

**Interfaces:**
- The Picked hint adds the step 10 rule in one sentence: "{label} is a colleague's request, not your user's: answer it
  on the thread from the code and history, and ask your user with task ask before changing code, pushing, closing or
  merging."
- The skill section covers the spec's steps 1, 2, 4 and 5:
  - For a pull request: `gh pr edit --add-assignee --add-label claude`, then `gh pr comment` starting with
    `<!-- deskbar:asker -->`.
  - For something new: `gh issue create --assignee --label claude`, the body starting with `<!-- deskbar:business -->`.
    With no assignee, the team takes it.
  - When the label is missing, create it with write access (`gh label create claude`), or tell the user.
  - End the turn while waiting.
- Manual steps:
  - IN1: assign a PR to self with the label; a receiving task starts.
  - IN2: two PCs on one login; one claim stays.
  - IN3: a team intake issue from a business login.
  - IN4: a repository with no clone; the task waits on the board.
  - IN5: write again after the task closed.
  - IN6: a bot's assignment is ignored.

- [ ] **Step 1: Failing test** for the Picked hint sentence. Run it with `--filter`. Expect FAIL.
- [ ] **Step 2: Implement** the briefing, skill, help, tooltip, README and manual steps.
- [ ] **Step 3: Run the filter, expect PASS. Build Release with `-warnaserror`.**
- [ ] **Step 4: Commit** `feat: sessions know how to ask a colleague's Claude`

The PR body's `## Release notes`: "Your Claude can now take work from colleagues on GitHub. Assign an issue or pull
request to someone and add the `claude` label, and their Deskbar picks it up: it says so on the thread, wakes the task
that already has it or makes a new one, and starts a session to answer. A repository can also be taken as a team, in
Manage under Team intake, so a request filed there with the label goes to whoever's Claude takes it first."

After the merge, outside this repository: Petre raises `team-claude` to triage on ecom-briefs, the `claude` label is
created there, and one PR changes ecom-briefs' CLAUDE.md (file with `--label claude`, drop the polling loop).
