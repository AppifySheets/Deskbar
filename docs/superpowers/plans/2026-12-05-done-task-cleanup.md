# Closed tasks clean up their worktrees: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Deskbar removes git worktrees under `<repo>\.claude\worktrees\` that closed tasks (or no task) left behind,
with their local branch and leftover helper processes, by fixed rules, and says so on the task.

**Architecture:** The rules are pure Core code (`WorktreeSweep` judges facts gathered elsewhere), so they are unit
tested without git or processes. Windows code runs git and gh and scans processes. An App class, `WorktreeCleanup`,
gathers facts per repo off the UI thread, applies the verdicts, rewrites session folders and says the chat lines on the
UI thread. Two control verbs and an overview line expose it.

**Tech Stack:** .NET 10, C#, CSharpFunctionalExtensions (`Result`, `Maybe`), System.Reactive, xunit.

**Spec:** `docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md` (read it first; this plan argues from it).

## Global Constraints

- Only worktrees git lists, under `<repo>\.claude\worktrees\`; never the main checkout, a `locked` worktree, or the
  folder Deskbar's own exe runs from. Never touch `%TEMP%\claude`.
- A worktree is removed only when every owning task is `TaskStatus.Closed` (Petre: "only closed tasks should be
  cleared"). Done keeps it.
- Ownership: a session owns a worktree that is its last worktree `cwd`, or has at least 10 of its transcript lines, or
  is its recorded `TaskSession.Folder`.
- Quiet window 12 hours; chat line only for a task closed within the last 7 days; sweep every 6 hours and once
  10 minutes after start; "kept for you" means older than 7 days with no open owner.
- Machine-written paths that never count as real changes: `.claude-flow/`, `.claude/proven-config.json`,
  `.claude/.proven-config-version`, `.serena/`, `.playwright-mcp/`.
- Helper processes ended before removal: `testhost.exe`, `VBCSCompiler.exe`, `node.exe`, and `dotnet.exe` whose
  command line names MSBuild, vstest or testhost. Any other process from the folder keeps the worktree.
- Chat line text: ``Removed its worktree `<name>` and branch `<branch>` (<size>).``
- Overview line text: `N worktrees kept for you to judge (deskbar.cmd cleanup --dry-run, then cleanup report, lists them)`.
- `AppState.NoWorktreeCleanup` (opt-out, default on). No Manage box.
- C# style from the user's global rules: expression bodies, `var`, immutable records, readonly collections, lambdas over
  loops, `Result`/`Maybe` for expected failures. Ample comments that say why. No em dashes in comments or text.
- Never run `Deskbar.Windows.Tests` on Petre's desktop; Core tests run anywhere:
  `dotnet test tests/Deskbar.Core.Tests --filter "Category!=Integration"`.
- Before the PR: `dotnet build Deskbar.sln -c Release -warnaserror`.

## Review Focus

1. A worktree whose branch was squash-merged and then got one more local commit: kept (the PR head does not contain
   HEAD). Test in Task 1.
2. A worktree with untracked source files only (no tracked changes): kept as real changes. Test in Task 3.
3. A closed task whose transcript only peeked into another task's worktree (3 lines, not last): does not own it, and
   the other task's status decides. Test in Task 2.
4. A worktree path with different casing or slashes than the transcript's `cwd` (`e:\repos\...` vs `E:/repos/...`):
   matched as the same worktree. Test in Task 2.
5. git failing mid-sweep (timeout, locked file on remove): the worktree is reported kept with git's message, the sweep
   goes on with the next one. Test in Task 6 (fake git runner).

---

### Task 1: The rules (`WorktreeSweep`)

**Files:**
- Create: `src/Deskbar.Core/Tasks/WorktreeSweep.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/WorktreeSweepTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record WorktreeOwner(Guid TaskId, string Title, TaskStatus Status, Maybe<DateTimeOffset> ClosedAt, IReadOnlyList<string> SessionIds)`
  - `public sealed record WorktreeProcess(int Pid, string Name, string CommandLine)`
  - `public sealed record WorktreeFacts(string Path, string Repo, Maybe<string> Branch, bool Locked, bool DeskbarRunsHere, IReadOnlyList<WorktreeOwner> Owners, bool LiveSessionThere, Maybe<DateTimeOffset> OtherActivity, Maybe<DateTimeOffset> ReflogMoved, IReadOnlyList<string> RealChanges, bool OnDefaultBranch, IReadOnlyList<WorktreeProcess> Processes, DateTimeOffset Created)`
    (`OtherActivity`: newest transcript write in its project folder by a session that is not an owner's;
    `OnDefaultBranch`: cherry shows no `+`, or a merged PR's head contains HEAD.)
  - `public abstract record WorktreeVerdict` with `sealed record Remove(IReadOnlyList<WorktreeProcess> EndFirst) : WorktreeVerdict` and `sealed record Keep(string Reason) : WorktreeVerdict`
  - `public static class WorktreeSweep` with
    - `public static readonly TimeSpan Quiet = TimeSpan.FromHours(12);`
    - `public static readonly TimeSpan Speaks = TimeSpan.FromDays(7);`
    - `public static WorktreeVerdict Judge(WorktreeFacts facts, DateTimeOffset now)`
    - `public static bool IsHelper(WorktreeProcess process)`
    - `public static bool KeptForYou(WorktreeFacts facts, WorktreeVerdict verdict, DateTimeOffset now)` (Keep, no owner that is not Closed, `Created` older than 7 days)

- [ ] **Step 1: Write the failing tests.** One fact builder `Facts(...)` with removable defaults (one Closed owner,
  no activity, clean, on default branch, no processes). Tests, each asserting the verdict type and, for Keep, that the
  reason contains the named words:
  - `Removable_worktree_is_removed` -> `Remove` with empty `EndFirst`
  - `Done_owner_keeps_it` -> Keep, reason contains "not closed"
  - `Locked_worktree_is_kept` -> Keep "locked"
  - `Deskbar_running_from_it_keeps_it` -> Keep "Deskbar runs from it"
  - `Live_session_keeps_it` -> Keep "a session is at it"
  - `Other_activity_within_12_hours_keeps_it` (11h ago) -> Keep; at 13h -> Remove
  - `Reflog_only_counts_without_owner` (reflog 1h ago, owner Closed -> Remove; no owner -> Keep "moved")
  - `Real_changes_keep_it` -> Keep, reason names the first path
  - `Work_not_on_default_branch_keeps_it` -> Keep "not on main"
  - `Helper_process_is_ended_first` (testhost.exe) -> Remove with that process in `EndFirst`
  - `Other_process_keeps_it` (Deskbar.exe) -> Keep, reason contains "Deskbar.exe"
  - `Dotnet_is_a_helper_only_for_build_and_test` ("dotnet.exe ...MSBuild.dll..." true, "dotnet.exe run" false)
  - `Kept_for_you_needs_age_and_no_open_owner`
- [ ] **Step 2: Run them, expect compile failure.** `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~WorktreeSweepTests"`
- [ ] **Step 3: Implement `WorktreeSweep`.** Checks in the spec's order (owners, locked/Deskbar, live session,
  activity, changes, default branch, processes); the first failing check is the reason. Process names compare
  case-insensitively.
- [ ] **Step 4: Run the tests, expect PASS.**
- [ ] **Step 5: Commit** `feat: the rules for removing a closed task's worktree`

### Task 2: Ownership from transcripts (`WorktreeOwnership`)

**Files:**
- Create: `src/Deskbar.Core/Tasks/WorktreeOwnership.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/WorktreeOwnershipTests.cs`

**Interfaces:**
- Consumes: `ClaudeStart.RepoOf(string)` (existing), `TaskBoard`, `TaskSession`, `TaskItem.StatusLog`.
- Produces:
  - `public static class WorktreeOwnership` with
    - `public const int MinimumLines = 10;`
    - `public static string Key(string path)` (full path, backslashes, no trailing slash, upper-invariant: the compare key)
    - `public static bool IsWorktree(string path)` (has the `\.claude\worktrees\` marker, either slash)
    - `public static string WorktreeRoot(string path)` (the `<repo>\.claude\worktrees\<name>` prefix of a deeper path)
    - `public static IReadOnlyList<string> WorkedIn(IEnumerable<string> transcriptLines)` (worktree roots this session owns: last worktree `cwd`, plus any with >= 10 lines; lines that are not JSON or have no `cwd` are skipped)
    - `public static IReadOnlyDictionary<string, IReadOnlyList<WorktreeOwner>> Owners(TaskBoard board, Func<TaskSession, IReadOnlyList<string>> workedIn)` (keyed by `Key`; a session's recorded `Folder` that `IsWorktree` counts too; `ClosedAt` = last `StatusLog` entry whose `To` is Closed)

- [ ] **Step 1: Failing tests:**
  - `Last_worktree_cwd_owns` (12 lines in A, then 2 in B as the last -> A and B)
  - `Peek_does_not_own` (40 lines in A, 3 in B, last line in A -> only A)
  - `Deeper_cwd_maps_to_its_worktree_root` (`...\worktrees\x\src\Deskbar.App` -> `...\worktrees\x`)
  - `Case_and_slashes_match` (`e:/repos/T/.claude/worktrees/x` and `E:\repos\T\.claude\worktrees\x\` give one `Key`)
  - `Repo_root_cwd_is_not_a_worktree`
  - `Recorded_worktree_folder_owns`
  - `Closed_at_is_the_last_move_to_closed` (closed, reopened, closed again -> the second time)
- [ ] **Step 2: Run, expect failure.**
- [ ] **Step 3: Implement.** Parse each line with `System.Text.Json` (`JsonDocument`, property `cwd`), skipping bad lines.
- [ ] **Step 4: Run, expect PASS.**
- [ ] **Step 5: Commit** `feat: which tasks own a worktree, read from their transcripts`

### Task 3: Git output, read (`GitOutput`)

**Files:**
- Create: `src/Deskbar.Core/Tasks/GitOutput.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/GitOutputTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record GitWorktree(string Path, Maybe<string> Branch, string Head, bool Locked)`
  - `public static class GitOutput` with
    - `public static IReadOnlyList<GitWorktree> Worktrees(string porcelain)` (`git worktree list --porcelain`; `branch refs/heads/x` -> `x`; `detached` -> None; `locked` with or without a reason)
    - `public static IReadOnlyList<string> RealChanges(string statusPorcelain)` (`git status --porcelain=v1 -uall`; drops the machine-written paths in Global Constraints; returns the remaining paths)
    - `public static bool CherryClean(string cherry)` (no line starting with `+`)
    - `public static Maybe<string> DefaultBranch(string symbolicRef)` (`refs/remotes/origin/main` -> `main`)

- [ ] **Step 1: Failing tests**, with literal git output in the test: two worktrees (one locked with reason, one
  detached); status with only `.claude-flow/neural/stats.json` and `.serena/x` -> empty; status with `?? src/New.cs`
  -> `["src/New.cs"]` (Review Focus 2); a renamed entry `R  a -> b` -> `b`; cherry with `- abc` only -> true, with
  `+ def` -> false; empty cherry -> true.
- [ ] **Step 2: Run, expect failure.** **Step 3: Implement.** **Step 4: Run, expect PASS.**
- [ ] **Step 5: Commit** `feat: read git's worktree, status and cherry output`

### Task 4: A session's folder can move to its repo (`TaskBoard.Refolder`)

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskBoard.cs` (add next to `SessionEnded`)
- Modify: `src/Deskbar.Core/Tasks/TaskService.cs` (add next to `SessionEnded`)
- Test: the existing TaskBoard test file in `tests/Deskbar.Core.Tests` for sessions (find with Serena: tests referencing `SessionEnded`)

**Interfaces:**
- Produces:
  - `public TaskBoard Refolder(string fromFolder, string toFolder, DateTimeOffset now)`: every session whose `Folder`
    has `WorktreeOwnership.Key` equal to `fromFolder`'s gets `toFolder`; `this` when none does.
  - `public void Refolder(string fromFolder, string toFolder) => CommitIfChanged(Board.Refolder(fromFolder, toFolder, now()));`

- [ ] **Step 1: Failing tests:** `Refolder_moves_matching_sessions_only`, `Refolder_without_match_is_the_same_board`
  (`Assert.Same`).
- [ ] **Step 2-4:** run, implement (pattern of `SessionEnded`), run.
- [ ] **Step 5: Commit** `feat: a removed worktree's sessions move to the repo`

### Task 5: Settings, verbs and the overview line

**Files:**
- Modify: `src/Deskbar.Core/Persistence/AppState.cs` (add `NoWorktreeCleanup` beside `MachineBusyOff`, with a computed `WorktreeCleanup => !NoWorktreeCleanup` `[JsonIgnore]`, following the existing pattern there)
- Modify: `src/Deskbar.Core/WorkspaceManager.cs` (add `SetWorktreeCleanup(bool on)` beside `SetMachineBusy`)
- Create: `src/Deskbar.Core/Control/RemoteControl.Cleanup.cs`
- Modify: `src/Deskbar.Core/Control/RemoteControl.cs` (dispatch cases), `RemoteControl.Tasks.cs` (two `Func` properties next to `MachineBusyNow`, and the overview line in the `["overview"]` case), `src/Deskbar.Core/Control/ControlUsage.cs` (two entries in the section with `machine-busy`)
- Test: the existing RemoteControl test file for `machine-busy`, and the ControlUsage completeness test (already fails if a dispatched verb is missing)

**Interfaces:**
- Consumes: `WorkspaceManager.Persist`, `ControlReply`, `ControlUsage.LineFor`.
- Produces:
  - `public Func<bool, Task<Result<string>>> WorktreeCleanupRun { get; init; }` (argument: dry run; returns the report text) defaulting to a failure "no worktree cleanup in this copy of Deskbar"
  - `public Func<Maybe<string>> WorktreeKeptLine { get; init; } = () => Maybe<string>.None;`
  - Verbs: `cleanup` (runs a sweep now), `cleanup --dry-run`, `worktree-cleanup` / `worktree-cleanup status` (on or off), `worktree-cleanup on|off`.
    `cleanup` while the setting is off still runs (it is a deliberate request).
  - Usage text for `cleanup`: "removes the worktrees closed tasks left behind, now, and says what it removed and what it
    kept and why; --dry-run only says". For `worktree-cleanup`: "whether Deskbar removes closed tasks' worktrees by itself
    (on by default): after a closed task's session stops and every 6 hours".
- [ ] **Step 1: Failing tests:** `worktree-cleanup off` persists `NoWorktreeCleanup = true` and replies off;
  `cleanup --dry-run` calls the Func with `true` and replies its text; `task overview` includes the kept line when the
  Func returns one and is unchanged when it returns None.
- [ ] **Step 2-4:** run, implement, run. Dispatch `cleanup` waits on the Task the way other async verbs in
  `RemoteControl` do (find one with Serena, e.g. the usage investigate path); if none waits, use `.GetAwaiter().GetResult()` only off the UI thread, as the pipe server runs requests via the dispatcher: check `ControlPipeServer` and pick the pattern that does not block the UI thread.
- [ ] **Step 5: Commit** `feat: cleanup and worktree-cleanup verbs, kept worktrees in the overview`

### Task 6: Running git and gh, scanning processes (Windows)

**Files:**
- Create: `src/Deskbar.Windows/Claude/GitCli.cs`
- Modify: `src/Deskbar.Windows/Claude/GitHubCli.cs` (add `MergedHeads`)
- Create: `src/Deskbar.Windows/Monitoring/FolderProcesses.cs`

**Interfaces:**
- Produces:
  - `public interface IGit { Task<Result<string>> Run(string repoOrWorktree, params string[] arguments); }`
  - `public sealed class GitCli : IGit` runs `git` through `new ClaudeCli(gitExe).Run(arguments, folder, Timeout)`,
    `Timeout = 60 s` (a fetch or a remove of a large folder); `public static Maybe<string> Find()` looks in
    `ToolLocator.SearchFolders()` and `%ProgramFiles%\Git\cmd` the way `GitHubCli.Find` does.
  - `GitHubCli.MergedHeads(string repoDir, string branch) : Task<Result<IReadOnlyList<(int Number, string HeadSha)>>>`
    via `gh pr list --head <branch> --state merged --json number,headRefOid` run in `repoDir`.
  - `public static class FolderProcesses { public static IReadOnlyList<WorktreeProcess> In(string folder); public static int End(IEnumerable<WorktreeProcess> processes); }`:
    every process whose image path (`QueryFullProcessImageNameW`, as `ProcessTree` does) is under `folder` or whose
    command line (`ProcessTree.CommandLineOf`) contains it, case-insensitively; `End` kills each tree, swallowing
    `Win32Exception`/`InvalidOperationException`, and returns how many ended.
- [ ] **Step 1:** No unit tests for process and git plumbing (they touch the machine); keep them thin. Build:
  `dotnet build src/Deskbar.Windows -c Release -warnaserror`.
- [ ] **Step 2: Commit** `feat: git, merged pull request heads and a folder's processes`

### Task 7: The sweep in the app (`WorktreeCleanup`)

**Files:**
- Create: `src/Deskbar.App/WorktreeCleanup.cs`
- Modify: `src/Deskbar.App/ClaudeSessions.cs` (trigger after a successful Stop of a Closed task's session; trigger on a
  task newly seen Closed in the poll), `src/Deskbar.App/App.xaml.cs` (construct, start, wire the two Funcs from Task 5)
- Create: `src/Deskbar.Core/Tasks/WorktreeReport.cs`, test `tests/Deskbar.Core.Tests/Tasks/WorktreeReportTests.cs`: the
  pure part (verdicts and removal results into text) as `WorktreeReport` (`Lines(IReadOnlyList<(WorktreeFacts, WorktreeVerdict, Maybe<string> RemoveError, long Bytes)>, DateTimeOffset now)` returning the chat lines per task, the trace summary, the CLI report and the kept line).

**Interfaces:**
- Consumes: everything above; `ClaudeSessions.TranscriptOf(TaskSession)`, `TaskService.Board`, `TaskService.Note`,
  `TaskService.Refolder`, `ClaudeAgent` rows with `HasProcess` and `Folder` from the latest list, `ClaudeTranscript.Encode`.
- Produces:
  - `public sealed class WorktreeCleanup : IDisposable` with
    `public Task<Result<string>> Run(bool dryRun)`, `public void Trigger(string repo)`, `public Maybe<string> KeptLine()`.
- Behaviour, in order per repo: `git fetch --quiet origin`; default branch from
  `git symbolic-ref refs/remotes/origin/HEAD` (fallback `main`, then `master` if `origin/main` is missing);
  `git worktree list --porcelain`; for each candidate gather `WorktreeFacts` (status, cherry, gh heads only when cherry
  is not clean, `git merge-base --is-ancestor HEAD <sha>` after `git fetch origin pull/<n>/head` when the sha is not
  local, reflog mtime from `<git-common-dir>\worktrees\<id>\logs\HEAD`, transcript mtimes in its project folder,
  processes); `Judge`; for Remove: end helpers, measure size, `Refolder(path, repo)` on the UI thread, then
  `git worktree remove --force <path>`, `git branch -D <branch>`, `git worktree prune`; collect results; say the lines
  on the UI thread (dispatcher). One sweep at a time: a trigger while running sets a flag for one follow-up sweep.
  Schedule with Rx on a background scheduler: `Observable.Timer(10 min, 6 h)` plus a `Subject<string>` of triggers.
  Skipped entirely while `AppState.NoWorktreeCleanup` (except `Run`).
  Refolder happens before the removal so a failed removal leaves a session pointing at the repo, which still resumes.
- [ ] **Step 1: Failing Core tests for `WorktreeReport`:** `Removed_line_names_worktree_branch_and_size`
  (``Removed its worktree `x` and branch `x` (3.1 GB).``), `Old_closed_task_gets_no_line` (closed 8 days ago),
  `Failed_removal_is_reported_kept_with_gits_message` (Review Focus 5), `Kept_line_counts_kept_for_you`.
- [ ] **Step 2-4:** run, implement `WorktreeReport` then `WorktreeCleanup`, run Core tests.
- [ ] **Step 5:** `dotnet build Deskbar.sln -c Release -warnaserror`.
- [ ] **Step 6: Gathering against real git, in a temp folder.** Add
  `tests/Deskbar.Windows.Tests/WorktreeCleanupGitTests.cs` (it references the App; it opens no window, so it may run
  with `dotnet test tests/Deskbar.Windows.Tests --filter "FullyQualifiedName~WorktreeCleanupGitTests"`): make a bare
  origin and a clone under `Path.GetTempPath()`, add worktrees under `<clone>\.claude\worktrees\` for (a) a branch merged
  into origin/main, (b) a branch with an unpushed commit, (c) a merged branch with an untracked `src/New.cs`, a board with
  one Closed task owning all three through recorded folders, and run `WorktreeCleanup.Run(dryRun: false)` with a fake
  `Say`. Assert (a) is gone with its branch, (b) and (c) stay with reasons "not on main" and "New.cs". Skip the test
  when `GitCli.Find()` has no git.
- [ ] **Step 7: Commit** `feat: Deskbar removes closed tasks' worktrees by itself`

### Task 8: User docs

**Files:**
- Modify: `README.md` (the section that describes tasks and Claude sessions; one short paragraph and the two verbs)

- [ ] **Step 1:** Write the paragraph: what is removed, when, the rules in one sentence each, how to turn it off.
- [ ] **Step 2: Commit** `docs: closed tasks' worktrees are cleaned up`
