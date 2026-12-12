# Sort-out Session Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A "Sort it out" target on both add boxes that starts a short Sonnet session outside every repo; it asks Petre what it needs, then hands the task to a fresh session in the right workspace and repo.

**Architecture:** A task flag `SortingOut` marks a task an intake session holds. The session runs in `<state dir>\sort-out`, joins the task like any session and gets its own SessionStart briefing (chosen by the flag). A new session verb `task hand-off` moves the task, detaches the intake session (the existing "moved" mark) and starts the repo session through the normal capped start.

**Tech Stack:** C# / .NET 10, WPF, CSharpFunctionalExtensions, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-12-intake-session-design.md`

## Global Constraints

- The word "intake" is taken: the pipe already has an `intake` command (`IntakeCommand`, `RemoteControl.ClaudeHook.cs` ~L1752, the team-repo list). Everything new is named **sort-out**: `SortingOut`, `SortOutSession`, `task add --sort-out`, `task hand-off`. User-facing copy: chip entry "Sort it out", placeholder "Add, and Claude sorts out where…", line text while it runs "sorting out", line menu "Sort it out again".
- Model for the sort-out session: `"sonnet"`.
- Folder: `Path.Combine(stateDir, "sort-out")`, under the state dir so `DESKBAR_APPDATA` covers dev builds.
- The briefing comes from the SessionStart hook (as the manager's does), not from a CLAUDE.md in the folder. This replaces design step 3's CLAUDE.md (the hook is the existing mechanism and the design's intent, its own briefing, is kept).
- Every new pipe verb is listed in `ControlUsage` (a test fails otherwise).
- The sort-out session never edits files, runs git or builds; its briefing says so.
- Tests: `Deskbar.Core.Tests` filtered to the test at hand may run locally; `Deskbar.Windows.Tests` run on CI only. Before the PR: `dotnet build Deskbar.sln -c Release -warnaserror`.
- C# style per the user's CLAUDE.md: expression bodies, `init` over `set`, readonly collections, `Result` for expected failures, ample comments carrying the why.

## Review Focus

1. A sort-out session that ends without a hand-off (stopped, crashed, background sweep) must clear `SortingOut`, or the task never gets triaged again. Task 4 pins both end paths.
2. A free task added the ordinary way ("none") must not be guessed into `<state dir>\sort-out` by a later Start. Task 3 pins it.
3. `task hand-off` from a session that is not the sort-out session of a `SortingOut` task is refused, so an ordinary task session cannot use it to jump workspaces. Task 4 pins it.
4. A hand-off to a workspace name that does not resolve, or a folder that does not exist, leaves the task untouched and the sort-out session still attached (all or nothing). Task 4 pins it.
5. The chip's "Sort it out" pick survives the add box's follow-the-foreground behaviour: switching desktop does not silently turn it back into a workspace. Task 5 pins it.

---

### Task 1: The `SortingOut` flag, stored

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskItem.cs` (init property next to `Brief`, ~L609)
- Modify: `src/Deskbar.Core/Tasks/JsonTaskStore.cs` (`TaskDto` ~L149, `ToDto` ~L552, `FromDto` ~L702)
- Test: `tests/Deskbar.Core.Tests/Tasks/JsonTaskStoreTests.cs` next to `A_brief_reads_back`

**Interfaces:**
- Produces: `public bool SortingOut { get; init; }` on `TaskItem` (default false). DTO member `bool? SortingOut` with `[JsonIgnore(Condition = WhenWritingNull)]`, written only when true. `CurrentVersion` stays 2.

- [ ] **Step 1: Failing tests** `A_sorting_out_flag_reads_back` (save a task with `SortingOut = true`, load, assert true) and `A_task_not_sorting_out_writes_no_flag` (serialized JSON does not contain `"SortingOut"`).
- [ ] **Step 2:** Run `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~JsonTaskStoreTests"`; expect the two to fail.
- [ ] **Step 3:** Add the property and the DTO mapping both ways.
- [ ] **Step 4:** Same command; expect pass.
- [ ] **Step 5:** Commit `feat: tasks carry a sorting-out flag`.

### Task 2: Adding a sort-out task, and its folder

**Files:**
- Create: `src/Deskbar.Core/Tasks/SortOutSession.cs`
- Modify: `src/Deskbar.Core/Tasks/TaskService.cs` (`AddNote` ~L118)
- Modify: `src/Deskbar.Core/Control/RemoteControl.Tasks.cs` (`TaskAdd` ~L987), `src/Deskbar.Core/Control/ControlUsage.cs` (`task add` line ~L114)
- Test: `tests/Deskbar.Core.Tests/Tasks/SortOutSessionTests.cs` (new), `tests/Deskbar.Core.Tests/RemoteControlTaskTests.cs`

**Interfaces:**
- Produces:
  - `public static class SortOutSession { public const string FolderName = "sort-out"; public const string Model = "sonnet"; public static string FolderIn(string stateDir); public static bool IsSortOutFolder(string stateDir, string folder); }` (`IsSortOutFolder` compares with `ClaudeStart.FolderKey`, so case and trailing slashes do not matter).
  - `TaskService.AddSortOut(string title, Quadrant quadrant = Quadrant.IV, string description = "") : Result<TaskItem>` that adds a free task (`WorkspaceId` none) with `SortingOut = true`.
  - Pipe: `task add --sort-out <title>|-` replies with the new task's JSON as `task add` does.

- [ ] **Step 1: Failing tests** `FolderIn_is_sort_out_under_the_state_directory`; `IsSortOutFolder_ignores_case_and_a_trailing_slash`; `AddSortOut_makes_a_free_task_sorting_out`; `Task_add_with_sort_out_adds_a_free_sorting_out_task`; `ControlUsage` coverage test still passes.
- [ ] **Step 2:** Run the filtered tests; expect fail.
- [ ] **Step 3:** Implement. `AddSortOut` reuses `AddNote`'s board path and sets the flag in the same change (one save, no window where the task exists unflagged and triage could take it).
- [ ] **Step 4:** Run; expect pass.
- [ ] **Step 5:** Commit `feat: a task can be added to be sorted out`.

### Task 3: Triage and folder guesses leave sort-out alone

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskTriage.cs` (`Wanted` L99)
- Modify: `src/Deskbar.Core/Tasks/ClaudeStart.cs` (`Folders` L346, `NewTaskFolders` L371)
- Modify: the callers that build `hidden` for those two (`ClaudeTaskActions` in `src/Deskbar.App`) to add `SortOutSession.FolderIn(stateDir)`
- Test: `tests/Deskbar.Core.Tests/Tasks/TaskTriageTests.cs`, `tests/Deskbar.Core.Tests/Tasks/ClaudeStartTests.cs`

**Interfaces:**
- Consumes: `SortOutSession.FolderIn` (Task 2).
- Produces: `TaskTriage.Wanted` returns false while `task.SortingOut`. `ClaudeStart.Folders` skips the task's newest session when that session's folder is in `hidden`, falling back to the next newest or to `NewTaskFolders`. `NewTaskFolders` already filters `hidden` for guesses; the test proves it for the sort-out folder.

- [ ] **Step 1: Failing tests** `A_task_being_sorted_out_is_not_triaged`; `A_hidden_newest_session_folder_is_not_the_tasks_folder` (task whose only session ran in `C:\state\sort-out`, `hidden` holds it: `Folders` returns no entry equal to it); `A_free_task_does_not_guess_another_free_tasks_sort_out_folder`.
- [ ] **Step 2:** Run filtered; expect fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run; expect pass.
- [ ] **Step 5:** Commit `fix: triage and folder guesses skip a task being sorted out`.

### Task 4: `task hand-off`, and the end of a sort-out session

**Files:**
- Modify: `src/Deskbar.Core/Tasks/TaskBoard.cs` (new `HandOff`; `SessionEnded` L771; reuse the mark in `WithoutSessionElsewhere` L2527)
- Modify: `src/Deskbar.Core/Tasks/TaskService.cs` (new `HandOff`; `SessionEnded` L1406, `EndedByUser` L1416)
- Modify: `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs` (session verbs L1410-1422 and the allowed-verbs lists at L168 and L316), `src/Deskbar.Core/Control/RemoteControl.Tasks.cs` (start through `TaskSessionCommands`), `ControlUsage.cs`
- Test: `tests/Deskbar.Core.Tests/JoinHandOverTests.cs`, `tests/Deskbar.Core.Tests/RemoteControlTaskTests.cs`

**Interfaces:**
- Consumes: `SortingOut` (Task 1), `ResolveWorkspace` (existing, used by `task move` L240).
- Produces:
  - `TaskBoard.HandOff(string sessionId, Guid workspace, DateTimeOffset now) : Result<TaskBoard>`: refuses unless the session's task has `SortingOut` and the session is live on it; sets `WorkspaceId`, clears `SortingOut`, marks the session moved and ended (same mark as `WithoutSessionElsewhere`).
  - `TaskService.HandOff(string sessionId, Guid workspace) : Result<TaskItem>`.
  - Session verb `task hand-off <workspace> --folder <path> --session <id>`: resolves the workspace and checks the folder exists first (exit non-zero, nothing changed, on either failure), then `HandOff`, then starts the repo session with the same call `TaskStart` makes (capped, default model). Reply names the new session's start result. `ControlUsage` entry: `new("task", "hand-off <workspace> --folder <path> --session <session>", "a sort-out session files its task in a workspace and starts its session in that folder")`.
  - `TaskBoard.SessionEnded` and `EndedByUser`: when the ended session belongs to a `SortingOut` task, clear the flag (task stays free).

- [ ] **Step 1: Failing tests**
  - `Hand_off_moves_the_task_clears_sorting_out_and_detaches_the_session`
  - `Hand_off_from_a_session_of_an_ordinary_task_is_refused` (Review Focus 3)
  - `Hand_off_to_an_unknown_workspace_changes_nothing` and `Hand_off_to_a_missing_folder_changes_nothing` (Review Focus 4)
  - `After_a_hand_off_a_start_is_not_refused_as_held` (the `HeldBySessionRefusal` path at RemoteControl.Tasks.cs ~L1111 does not fire)
  - `A_sort_out_session_ending_clears_the_flag` and `A_sort_out_session_ended_by_the_user_clears_the_flag` (Review Focus 1)
- [ ] **Step 2:** Run filtered; expect fail.
- [ ] **Step 3:** Implement. Verify where a background session's end reaches the board (the poll's unlisted sweep in `src/Deskbar.App/ClaudeSessions.cs`); if it does not call `TaskService.SessionEnded`, route it there and say so in a comment.
- [ ] **Step 4:** Run; expect pass.
- [ ] **Step 5:** Commit `feat: a sort-out session hands its task off`.

### Task 5: The sort-out briefing and the start

**Files:**
- Modify: `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs` (`StartBriefing` L1081)
- Modify: `src/Deskbar.Core/Tasks/SessionBriefing.cs` (new `SortOut`)
- Modify: `src/Deskbar.App/ClaudeTaskActions.cs` (new `StartSortOut`; `EnterStartsClaude` L669)
- Test: `tests/Deskbar.Core.Tests/RemoteControlClaudeHookTests.cs`, `tests/Deskbar.Core.Tests/Tasks/SessionBriefingTests.cs`

**Interfaces:**
- Consumes: `SortOutSession` (Task 2), `task hand-off` (Task 4).
- Produces:
  - `SessionBriefing.SortOut(ClaudeHookInput hook, TaskItem task, string shim) : string`. Copy says, in order: you are sorting out where this ask belongs and you do not do the work; read the task with its images, transcript and frames; list workspaces (`deskbar workspaces`) and the open tasks of the likely ones; ask Petre with `task ask` only when the workspace, the repo or the ask itself is unclear, with `--options` when the choices have names; write what you learned with `task brief`; if it duplicates or belongs under another task, link it (`task duplicate-of`, `task relate`, or make it a subtask) and stop; otherwise `task hand-off <workspace> --folder <repo>` and end; never edit files, run git or build.
  - `StartBriefing` returns `SessionBriefing.SortOut(...)` when `own` has `SortingOut`; otherwise unchanged.
  - `ClaudeTaskActions.StartSortOut(Guid taskId) : Task<Result>`: creates `SortOutSession.FolderIn(stateDir)` if missing, trusts it (the same trust call the manager folder gets; find it in `ManagerActions` by grepping "trust"), sets `SortingOut` if not set, then `ClaudeSessions.Start(task, folder, Maybe.From(SortOutSession.Model))`.
  - `EnterStartsClaude` returns true for a sort-out add even with no folders.

- [ ] **Step 1: Failing tests** `A_sort_out_task_gets_the_sort_out_briefing`; `An_ordinary_task_keeps_the_start_briefing`; `The_sort_out_briefing_names_hand_off_and_forbids_editing` (asserts the text contains `task hand-off` and "never edit").
- [ ] **Step 2:** Run filtered; expect fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run; expect pass.
- [ ] **Step 5:** Commit `feat: a sort-out session gets its own briefing`.

### Task 6: The chip entry, the add boxes and the line

**Files:**
- Modify: `src/Deskbar.App/WorkspaceChipMenu.cs` (use the `Extra` hook, L93)
- Modify: `src/Deskbar.App/FloatingBar.TaskList.cs` (`taskAddTarget` L592, `ChooseTaskTarget` L2799, `PlaceholderFor` L887, menus at L2498 and L2858, `CommitTaskNote` L2547, follow-the-foreground in `FollowCurrentWorkspace`)
- Modify: `src/Deskbar.App/TasksWindow.xaml.cs` (chip menu L4270, `AddFromBox` L4315, `EnterStartsClaudeOn` L4327, `TaskPlaceChoice`), `src/Deskbar.App/TasksBoard.cs` (`AddNoteAndStartClaude` L2139)
- Modify: the line's text and menu (where "On no workspace" is built) for "sorting out" and "Sort it out again"
- Modify: `docs/` user docs for the add box (per the features-update-docs rule)
- Test: `tests/Deskbar.Windows.Tests/WorkspaceChipMenuTests.cs`, `tests/Deskbar.Windows.Tests/FloatingBarTaskListTests.cs` (helper `PickTarget` L1164) — CI only

**Interfaces:**
- Consumes: `TaskService.AddSortOut` (Task 2), `ClaudeTaskActions.StartSortOut` (Task 5).
- Produces: bar field `bool taskAddSortOut` (true only when the chip's "Sort it out" was picked; picking any workspace or "none" clears it; it counts as `taskAddTargetPicked`, so following the foreground leaves it alone). Panel: `TaskPlaceChoice` gains `bool SortOut`. Enter with sort-out: `AddSortOut` then `StartSortOut`. Shift+Enter keeps its multiline meaning.

- [ ] **Step 1: Failing tests** `The_add_menu_offers_sort_it_out_after_none`; `Picking_sort_it_out_sets_the_placeholder` (equals "Add, and Claude sorts out where…"); `Sort_it_out_survives_a_desktop_switch` (Review Focus 5); `A_sorting_out_line_says_sorting_out_and_offers_sort_it_out_again`.
- [ ] **Step 2:** Build; the tests run on CI (push the branch, watch the run).
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** `dotnet build Deskbar.sln -c Release -warnaserror`; push; CI green.
- [ ] **Step 5:** Commit `feat: Sort it out on the add boxes`.

### Task 7: PR

- [ ] Strongest-model review of the whole diff; fix what it confirms.
- [ ] PR with `## Release notes` for users, the task link atop the body (`deskbar.cmd task link a9fee2c1-57e6-4af9-beb5-7d4ede23896e`), ending with `*opus5.5*`.
- [ ] Watch CI to green; ask Petre to merge via `task ask`.
