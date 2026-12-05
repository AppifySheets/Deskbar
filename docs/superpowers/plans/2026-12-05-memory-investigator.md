# Memory Investigator Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** When memory runs out, Deskbar starts a Claude investigation by itself, which frees what Claude sessions started or asks Petre through the manager.

**Architecture:** A second investigator on the usage investigator's machinery. Core gets the pure rules (memory trip, snapshot, stop guard, brief, start arguments); Deskbar.Windows reads processes and stops them; the App joins them (MemoryInvestigationActions) beside UsageInvestigationActions, sharing one extracted keeper for the stop-while-asking tick. The pipe gets `memory ...` verbs.

**Tech Stack:** C# / .NET 10, WPF, CSharpFunctionalExtensions (Result, Maybe), System.Reactive, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-05-memory-investigator-design.md` (read it first; this plan argues from it).

## Global Constraints

- Work in this worktree on branch `worktree-memory-investigator` (pushed as `memory-investigator`); one PR at the end with a `## Release notes` section for users.
- Follow the C# rules in the user's CLAUDE.md: expression bodies, `var`, readonly collections, no `private` keyword, Result/Maybe for expected failures, Rx over events, long explanatory comments.
- Reuse the usage investigator's record type `UsageInvestigation` and its pure helpers (`UsageInvestigations.IsOpen`, `Kept`, `Resting`, `AlertFrom`, `Ticked`) for memory records; memory records live in their own `AppState.MemoryInvestigations` list.
- Values from the spec: trip at the memory busy threshold (`BusySettings.Memory`, 90 by default) over `BusySettings.Minutes` (2), released under threshold minus `MachineLoad.MemoryGap` (5); cooldown 30 minutes after an investigation closes; 4 a day by default (`memory-investigations-per-day`; set to 0 turns automatic trips off entirely); model `sonnet` by default (`memory-investigator-model`); snapshot top 8 groups, top 12 processes, top 5 sessions, command lines cut to 160 characters; a repeated stop of the same program for the same session within 30 minutes is refused unless approved.
- Hard stop rules that `--approved` never lifts: a visible top-level window owned by the process or anything under it; a `claude` process; Deskbar's own process; system processes (`System`, `Idle`, `csrss`, `wininit`, `winlogon`, `services`, `lsass`, `smss`, `svchost`, `conhost` as a target).
- Investigator session: folder `<state dir>\memory-investigator`, name "Deskbar memory investigator", `--strict-mcp-config`, `--permission-mode dontAsk`, allowed shim verbs `task show`, `task comment`, `task ask`, `task status-line`, `task done`, `task add`, `task close`, `memory processes`, `memory stop`, `memory alert`, plus `claude agents --json`, and `Read`/`Glob`/`Grep` limited to the user profile and each owner session's folder, with Claude Code's `.credentials.json` and `**/.env*` denied.
- Never run Deskbar.Windows tests on Petre's desktop (memory note "Window tests on a hidden desktop"); never run integration tests; build `-c Release -warnaserror` before the PR.

## Review Focus

1. A pid reused between the snapshot and the stop: `memory stop` must re-read the process and refuse when its name or start time differ from the snapshot's.
2. A Claude session whose process chain passes through `cmd.exe`/`python.exe` (MCP servers are launched that way): the owner walk must not stop at shells the way `LaunchedBy.BackgroundSession` does.
3. Memory hovering at the threshold: the trip fires once per rising edge, not on every sample above it, and a further trip while an investigation is open only adds a line.
4. Petre replies on the task with something unrelated: `--approved` is accepted only for a pid that appears in the investigator's latest asking entry, after a later entry by the user.
5. The investigator stops a whole tree whose child owns a window (a dev Deskbar.exe started by a build script): the window check covers the whole tree, not only the root.

Each line has its test in the owning task below.

---

### Task 1: Memory trip rule and settings

**Files:**
- Create: `src/Deskbar.Core/Tasks/MemoryWatch.cs`
- Modify: `src/Deskbar.Core/Tasks/UsageInvestigation.cs` (Decide overload with gaps)
- Modify: `src/Deskbar.Core/Persistence/AppState.cs` (three properties beside the usage investigator's, at about line 408)
- Modify: `src/Deskbar.Core/WorkspaceManager.cs` (setters beside `SetUsageInvestigations`, about line 4936)
- Test: `tests/Deskbar.Core.Tests/Tasks/MemoryWatchTests.cs`, `tests/Deskbar.Core.Tests/Tasks/UsageInvestigationTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record MemoryWatchState(ImmutableQueue<LoadSample> Samples, bool Over)` with `static MemoryWatchState Empty`.
  - `public static class MemoryWatch { public static (MemoryWatchState State, bool Tripped) Next(MemoryWatchState state, LoadSample sample, BusySettings settings); public static double Average(MemoryWatchState state); }`: averages memory over `settings.Minutes` regardless of `settings.On`; `Over` turns true when the average reaches `settings.Memory` and false when it falls under `settings.Memory - MachineLoad.MemoryGap`; `Tripped` is true only on false→true. No trip until the window holds `settings.Minutes` of samples (as `MachineLoad.Next` measures).
  - `UsageInvestigations.Decide(past, board, trip, perDay, zone, TimeSpan sameSignalGap, TimeSpan anyGap)`; the existing signature calls it with `SameSignalGap`, `AnyGap`.
  - `public static class MemoryInvestigations { public static readonly TimeSpan Gap = TimeSpan.FromMinutes(30); public const int PerDay = 4; public const string DefaultModel = "sonnet"; public const string BusySignal = "memory"; public const string ReapSignal = "low-memory-stop"; }` (in `MemoryWatch.cs`).
  - `AppState.MemoryInvestigatorModel` (string?), `AppState.MemoryInvestigationsPerDay` (int, same 0 = default / -1 = none convention as usage), `AppState.MemoryInvestigations` (`IReadOnlyList<Tasks.UsageInvestigation>?`), `[JsonIgnore] MemoryInvestigatorModelInEffect`, `[JsonIgnore] MemoryInvestigationsPerDayInEffect`.
  - `WorkspaceManager.SetMemoryInvestigatorModel(string)`, `SetMemoryInvestigationsPerDay(int)`, `SetMemoryInvestigations(IReadOnlyList<UsageInvestigation>, DateTimeOffset now)` mirroring the usage setters.

- [ ] **Step 1: Write failing tests** `MemoryWatchTests`: `Trips_once_when_the_average_reaches_the_threshold` (2 minutes of 91% samples → one Tripped, more 91% samples → none), `Trips_with_the_hold_switched_off` (`settings.On = false` still trips), `Releases_under_threshold_minus_gap_then_trips_again` (91 → 84 → 91 gives two trips; 91 → 87 → 91 gives one), `Cpu_alone_never_trips`, `No_trip_before_the_window_is_full`. In `UsageInvestigationTests`: `Decide_with_gaps_waits_inside_the_given_gap` (closed 20 minutes ago, gap 30 → Wait; gap 15 → Start).
- [ ] **Step 2: Run them**: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~MemoryWatch|FullyQualifiedName~UsageInvestigationTests"`; expected: compile failure.
- [ ] **Step 3: Implement** `MemoryWatch`, the Decide overload, the AppState properties and WorkspaceManager setters (persist only on change, as the usage setters do).
- [ ] **Step 4: Run the tests**: expected PASS, and the existing UsageInvestigationTests still PASS.
- [ ] **Step 5: Commit**: `feat: memory watch trips on the memory average, hold or not`.

### Task 2: Process snapshot and owner lookup (Core, pure)

**Files:**
- Create: `src/Deskbar.Core/Tasks/MemorySnapshot.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/MemorySnapshotTests.cs`

**Interfaces:**
- Consumes: `ProcessFacts` (`Deskbar.Core.Domain`), `TaskBoard`, `LaunchedBy.PtyHostSession`, `ClaudeSessionProcess.Arguments`.
- Produces:
  - `public sealed record ProcessSample(int ProcessId, string Name, int ParentProcessId, long PrivateBytes, DateTimeOffset? Started, bool OwnsVisibleWindow)`.
  - `public sealed record ClaudeOwner(int ClaudeProcessId, string SessionId, Maybe<TaskItem> Task)`.
  - `public static class ProcessOwners { public static Maybe<string> SessionIdIn(string claudeCommandLine); public static Maybe<ClaudeOwner> Of(int processId, IReadOnlyDictionary<int, ProcessSample> byPid, Func<int, Maybe<string>> commandLineOf, TaskBoard board); public static IReadOnlyList<int> Tree(int processId, IReadOnlyDictionary<int, ProcessSample> byPid); }`. `SessionIdIn` reads, in order, the pty host id (`LaunchedBy.PtyHostSession`), `--session-id <id>`, and the file name of `--resume <path>.jsonl` or a bare `--resume <id>`. `Of` walks parents up to 16 hops through any process (shells and interpreters included), reads the command line only of processes named `claude`, and returns the first that yields a session id; the task is the board's task with a session whose id equals the found id or starts with it (the pty host gives 8 characters). `Tree` is the process and all its descendants.
  - `public sealed record SnapshotRow(ProcessSample Process, string CommandLine, Maybe<ClaudeOwner> Owner, Result Stoppable)`.
  - `public sealed record MemorySnapshot(DateTimeOffset At, double MemoryPercent, double TotalGb, double AverageForTrip, IReadOnlyList<(string Name, int Count, long Bytes)> Groups, IReadOnlyList<SnapshotRow> Top, IReadOnlyList<(ClaudeOwner Owner, long Bytes)> Sessions)` with `string Markdown(TimeZoneInfo zone)` and `string Short()` ("memory 96%, python.exe x16 27.3 GB, dotnet.exe x9 4.1 GB, Code.exe x31 3.0 GB").
  - `public static MemorySnapshot MemorySnapshots.Build(IReadOnlyList<ProcessSample> processes, Func<int, Maybe<string>> commandLineOf, TaskBoard board, double memoryPercent, double totalGb, double average, DateTimeOffset at, Func<int, Result> stoppable)`: groups top 8 by name, rows top 12 by private bytes with command lines cut to 160 characters, sessions top 5 by the summed private bytes of every process under each owner. `stoppable` is Task 3's guard without approval, so each row says whether `memory stop` would accept it.

- [ ] **Step 1: Write failing tests** against a fake process list modelled on 2026-12-05: daemon `claude` (pty host command line `claude.exe --bg-pty-host \\.\pipe\cc-daemon-37b43e613ddb8ec4-pty-4ca42453 ...`) → `claude --resume C:\...\4ca42453-42c0-44e9-bf8a-1b7db4736e1f.jsonl` → `serena.exe` → `python.exe` → `python.exe` (6.8 GB) → `cmd.exe` → `dotnet.exe`. Tests: `Owner_walks_through_shells_and_interpreters` (the 6.8 GB python resolves to session `4ca42453...` and its task on the board), `SessionIdIn_reads_pty_host_session_id_and_resume` (three command lines, three ids), `Groups_sum_by_name_largest_first`, `Top_rows_cut_command_lines_at_160`, `Sessions_sum_everything_under_each_owner`, `Process_with_no_claude_ancestor_has_no_owner`, `Markdown_names_the_owner_task_and_stoppable_flag`.
- [ ] **Step 2: Run them**: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~MemorySnapshot"`; expected: compile failure.
- [ ] **Step 3: Implement** `ProcessOwners` and `MemorySnapshots.Build` and the two renderings. Markdown: a heading line with memory now, total and the tripping average, then three small tables (groups, top processes with owner as `task <8-char id> "<title>"` or `session <id>` or `no Claude session`, sessions).
- [ ] **Step 4: Run the tests**: expected PASS.
- [ ] **Step 5: Commit**: `feat: memory snapshot ties each large process to its Claude session`.

### Task 3: The stop guard (Core, pure)

**Files:**
- Create: `src/Deskbar.Core/Tasks/MemoryStop.cs`
- Test: `tests/Deskbar.Core.Tests/Tasks/MemoryStopTests.cs`

**Interfaces:**
- Consumes: Task 2's `ProcessSample`, `ProcessOwners.Of`, `ProcessOwners.Tree`.
- Produces:
  - `public sealed record StopRecord(string SessionId, string ProgramName, DateTimeOffset At)`.
  - `public sealed record StopPlan(int ProcessId, IReadOnlyList<int> Tree, long Bytes, Maybe<ClaudeOwner> Owner)`.
  - `public static class MemoryStops { public static readonly TimeSpan CameBackWithin = TimeSpan.FromMinutes(30); public static Result<StopPlan> Check(int processId, IReadOnlyDictionary<int, ProcessSample> byPid, Func<int, Maybe<string>> commandLineOf, TaskBoard board, int ownProcessId, bool approved, IReadOnlyList<StopRecord> recent, DateTimeOffset now); public static bool Approved(TaskItem investigation, int processId); }`.
  - Refusal order and words (each a Result failure the session reads): "no process <pid>"; "that is Deskbar itself"; "that is a Claude Code process: closing a session is task close --stop-claude, the user's choice"; "<name> is a system process"; "<name> (or a process under it) has a window: the user closes their own apps"; then the two that `approved` lifts: "no Claude session started <name>: ask the user, then use --approved"; "<name> came back after a stop at HH:mm: ask the user, then use --approved".
  - `Approved` is true when the investigation task's thread has an entry by Claude with `asks` set whose text contains the pid as a whole word, followed by a later entry by the user. Read the thread type in `TaskItem` for the exact field names.

- [ ] **Step 1: Write failing tests**: one per refusal above, plus `Approved_lifts_no_claude_ancestor_and_came_back_only` (approved still refuses window, claude, Deskbar, system), `Window_anywhere_in_the_tree_refuses` (a windowless root whose grandchild owns a window), `Came_back_counts_the_same_program_for_the_same_session_only` (other session or 31 minutes later is accepted), `Approved_needs_the_pid_in_the_latest_question_and_a_later_user_reply` (pid in an older question, or no reply, or reply before the question → false), `Plan_sums_the_tree_bytes`.
- [ ] **Step 2: Run them**: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~MemoryStop"`; expected: compile failure.
- [ ] **Step 3: Implement** `MemoryStops.Check` and `Approved`.
- [ ] **Step 4: Run the tests**: expected PASS.
- [ ] **Step 5: Commit**: `feat: memory stop guard, hard rules and the two the user may lift`.

### Task 4: The investigator's start arguments, brief and titles (Core, pure)

**Files:**
- Create: `src/Deskbar.Core/Tasks/MemoryInvestigator.cs`
- Modify: `src/Deskbar.Core/Tasks/ManagerWakes.cs` (add `MemoryAlert` beside `UsageAlert`, line 99)
- Test: `tests/Deskbar.Core.Tests/Tasks/MemoryInvestigatorTests.cs`

**Interfaces:**
- Consumes: `ManagerSession.PicturesRule` (its path form, for the read rules), `ManagerSession.DisallowedTools`, `ClaudeStart.RemoteControlOff`, Task 2's `MemorySnapshot`.
- Produces:
  - Trips reuse `UsageTrip(DateTimeOffset At, string Signal, string Summary)` (UsageDigest.cs), its `Manual` signal included, so `UsageInvestigations.Decide` takes them as they are.
  - `public static class MemoryInvestigator { public const string FolderName = "memory-investigator"; public const string Name = "Deskbar memory investigator"; public static string FolderIn(string stateDir); public static bool IsInvestigator(string? folder, string investigatorFolder, Func<string, string> longPath); public static IReadOnlyList<string> StartArguments(string model, string shimPath, IReadOnlyList<string> readRoots, string ownFolder, string firstMessage); public static string SessionStartLine(string sessionId); public static string Brief(TaskItem task, UsageTrip trip, string shim, TimeZoneInfo zone); public static string Title(UsageTrip trip, TimeZoneInfo zone); public static string FurtherTrip(UsageTrip trip, MemorySnapshot snapshot, TimeZoneInfo zone); }`.
  - `StartArguments`: as `UsageInvestigator.StartArguments` with the verb list and read rules of the Global Constraints; `Read(<root>/**)`, `Glob(<root>/**)`, `Grep(<root>/**)` per root in the path form `PicturesRule` produces, and `--disallowedTools` adding `Read(~/.claude/.credentials.json)` and `Read(**/.env*)` to `ManagerSession.DisallowedTools`.
  - `Title`: "Memory 10:44: 96% in use" for the busy signal, "Memory 10:44: a command stopped for low memory" for the reap signal, "Memory 10:44: <note>" for a manual trip.
  - `Brief` covers, in order: who it is and what tripped; call the shim exactly as written with `--session`; 1. read the snapshot (`task show <id>`); 2. for each large holder decide working or idle and swollen, using command lines and that program's own logs (`Read`, `Glob`, `Grep`), never whole large files; 3. stop session-started idle holders with `memory stop <pid> --session <id>`, then `memory processes` to see what came back; 4. the three endings of spec section 3, with `memory alert - --session <id>` on stdin; name the pids in any question that proposes a stop, and use `memory stop <pid> --approved` only for what the user chose; never edit files, touch git, change settings, or message other sessions.
  - `ManagerWakes.MemoryAlert(string finding, TaskItem investigation)`: "Deskbar wake. Memory alert: <finding> ..." with the task's link, worded as `UsageAlert` is.

- [ ] **Step 1: Write failing tests**: `StartArguments_allow_exactly_the_spec_verbs` (every verb of the constraint present as `Bash(<shim> <verb>:*)`, `task start` and `usage alert` absent), `StartArguments_scope_reads_to_the_given_roots_and_deny_credentials`, `StartArguments_use_strict_mcp_config_and_dontAsk`, `Brief_names_the_task_the_shim_and_the_three_endings`, `Brief_limits_approved_to_the_users_choice`, `Titles_for_each_signal`, `MemoryAlert_carries_the_finding_and_the_task_link`.
- [ ] **Step 2: Run them**: expected compile failure.
- [ ] **Step 3: Implement** them.
- [ ] **Step 4: Run the tests**: expected PASS.
- [ ] **Step 5: Commit**: `feat: memory investigator brief, tools and alert wording`.

### Task 5: The pipe verbs

**Files:**
- Create: `src/Deskbar.Core/Control/RemoteControl.Memory.cs`
- Modify: `src/Deskbar.Core/Control/RemoteControl.cs` (dispatch, beside `usage-investigator-model` at line 255), `src/Deskbar.Core/Control/ControlUsage.cs` (help lines beside `usage investigate`, line 505), `src/Deskbar.Core/Control/RemoteControl.Tasks.cs` (init properties beside `InvestigatorFolder` and `UsageInvestigate`, line 1086), `src/Deskbar.Core/Control/RemoteControl.ClaudeHook.cs` (lines 376 and 698: the memory investigator's folder gets `MemoryInvestigator.SessionStartLine`)
- Test: `tests/Deskbar.Core.Tests/RemoteControlMemoryTests.cs`

**Interfaces:**
- Consumes: Tasks 1 to 4.
- Produces (init properties on the task-sessions bag, defaults refuse as `UsageInvestigate` does):
  - `string MemoryInvestigatorFolder`, `Func<string, Result<string>> MemoryInvestigate`, `Func<Result<string>> MemoryProcesses`, `Func<int, bool, string, Result<string>> MemoryStop` (pid, approved, session id).
- Verbs: `memory investigate [<note>]`; `memory processes`; `memory stop <pid> [--approved] --session <id>`; `memory alert <text>|- --session <id>`; `memory-investigator-model [<model>]`; `memory-investigations-per-day [<n>]`. `memory stop` and `memory alert` check the caller's folder first (`IsInvestigatorFolder` pattern, review risk 4 of the usage branch), then that the session is the open memory investigation's (`UsageInvestigations.AlertFrom` over `AppState.MemoryInvestigations`, with its refusal words changed for memory, or a small wrapper). `memory alert` mirrors `UsageAlert`, using `ManagerWakes.MemoryAlert` and `SetMemoryInvestigations`.

- [ ] **Step 1: Write failing tests** mirroring `RemoteControlUsageInvestigationTests`: `Memory_alert_refused_from_another_folder`, `Memory_alert_accepted_once_from_the_investigator`, `Memory_alert_without_manager_marks_the_task_urgent`, `Memory_stop_refused_from_another_folder`, `Memory_stop_passes_pid_approved_and_session`, `Memory_investigator_SessionStart_gets_its_own_line`, `Every_memory_verb_is_in_ControlUsage` (the existing dispatched-commands test covers it; run it).
- [ ] **Step 2: Run them**: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~RemoteControlMemory|FullyQualifiedName~ControlUsage"`; expected: compile failure or FAIL.
- [ ] **Step 3: Implement** the verbs and help lines.
- [ ] **Step 4: Run the tests**: expected PASS.
- [ ] **Step 5: Commit**: `feat: memory verbs on the control pipe`.

### Task 6: Reading and stopping processes (Deskbar.Windows)

**Files:**
- Create: `src/Deskbar.Windows/Monitoring/ProcessMemory.cs`
- Create: `src/Deskbar.Core/Abstractions/IProcessMemory.cs`

**Interfaces:**
- Consumes: `ProcessTree` (`Of`, `CommandLineOf`) in the same folder.
- Produces: `public interface IProcessMemory { IReadOnlyList<ProcessSample> Sample(); Maybe<string> CommandLineOf(int processId); Result Stop(IReadOnlyList<int> tree, int processId, DateTimeOffset? expectedStart); }`. `Sample` takes `Process.GetProcesses()` (name, `PrivateMemorySize64`), the parent and start time from `ProcessTree.Of` (it guards pid reuse), and the pids owning a visible top-level window from one `EnumWindows` pass (`IsWindowVisible`, `GetWindowThreadProcessId`; P/Invokes `CharSet.Unicode`). Never WMI (656 ms per process, see `ProcessTree.cs`). `Stop` re-reads the root's start time and fails when it differs from `expectedStart` (Review Focus 1), then kills the root with `Process.Kill(entireProcessTree: true)`.

- [ ] **Step 1: Implement** `ProcessMemory`; it is a thin OS adapter, tested through Task 7's fakes. Verify by hand instead: a throwaway `dotnet script` (in `$CLAUDE_JOB_DIR/tmp`, not the repo) that prints the top 5 rows of `Sample()` with owners. Expected: the large processes on this machine appear, each claude-started one with a session id.
- [ ] **Step 2: Commit**: `feat: read process memory and stop a tree, guarded by start time`.

### Task 7: The App: shared keeper, memory actions, wiring

**Files:**
- Create: `src/Deskbar.App/InvestigationKeeper.cs` (extracted from `UsageInvestigationActions.Tick`, `Stop`, `TraceCost`, `Update`)
- Modify: `src/Deskbar.App/UsageInvestigationActions.cs` (use the keeper; behaviour unchanged)
- Create: `src/Deskbar.App/MemoryInvestigationActions.cs`
- Modify: `src/Deskbar.App/ClaudeSessions.MachineBusy.cs` (`ObserveLoad` feeds `MemoryWatch.Next` and raises a trip; `BusyPauseTick` raises a reap trip once per stop at the point `ReapWaiting` first answers for a session)
- Modify: `src/Deskbar.App/App.xaml.cs` (construct `ProcessMemory` and `MemoryInvestigationActions` beside the usage ones near line 2301; set the four init properties; `leaveAlone` at line 2548 also asks `UsageInvestigations.Resting` over `MemoryInvestigations`)

**Interfaces:**
- Consumes: everything above.
- Produces:
  - `InvestigationKeeper(Func<IReadOnlyList<UsageInvestigation>> records, Action<IReadOnlyList<UsageInvestigation>, DateTimeOffset> save, TaskService tasks, ClaudeSessions sessions, IScheduler scheduler, Action<string>? trace, string tracePrefix)`, subscribing to `sessions.Live` itself.
  - `ClaudeSessions.MemoryTrips` (`IObservable<UsageTrip>`, a Subject inside), raised on the UI thread by `ObserveLoad` (signal `memory`, summary "<avg>% in use") and by `BusyPauseTick` (signal `low-memory-stop`, summary naming the task).
  - `MemoryInvestigationActions` with `Result<string> Investigate(string note)`, `Result<string> Trip(UsageTrip trip)`, `Result<string> Processes()`, `Result<string> Stop(int pid, bool approved, string sessionId)`. `Trip` skips automatic trips while `MemoryInvestigationsPerDayInEffect` is 0, otherwise follows `UsageInvestigations.Decide` with `MemoryInvestigations.Gap` for both gaps: AddLine writes `MemoryInvestigator.FurtherTrip` with a fresh `Short()`; Start or DigestOnly adds the task in the Deskbar workspace assigned to Claude, stores the record, takes the snapshot off the UI thread, writes its Markdown as the first line, then (Start only, and only while Claude tasks are on) starts the session through `ClaudeSessions.StartInvestigator` with read roots = the user profile plus each snapshot owner's session folder. `Stop` checks the session against the open memory record, runs `MemoryStops.Check` on a fresh sample (approved only when `MemoryStops.Approved` holds for the task), calls `IProcessMemory.Stop`, keeps a `StopRecord` in memory, writes a Deskbar line on the investigation task ("Stopped <name> (pid, N GB) under session <id> of task <id8> \"title\""), traces it, and answers the same words.

- [ ] **Step 1: Extract the keeper** and switch `UsageInvestigationActions` to it. Run `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~UsageInvestigation"`; expected PASS (behaviour unchanged).
- [ ] **Step 2: Write `MemoryInvestigationActions`** and the `ClaudeSessions` trip source; wire `App.xaml.cs`.
- [ ] **Step 3: Build**: `dotnet build Deskbar.sln -c Release -warnaserror`; expected: 0 warnings, 0 errors.
- [ ] **Step 4: Run the suite**: `dotnet test Deskbar.sln --filter "Category!=Integration"` with the Windows tests on a hidden desktop per the memory note; expected: all green.
- [ ] **Step 5: Commit**: `feat: memory starvation starts an investigation`.

### Task 8: Docs and the manual test script

**Files:**
- Modify: `README.md` (the feature list, where the usage investigator is described), `docs/superpowers/notes/manual-test-script.md` (new steps MI1 to MI6)

- [ ] **Step 1: Write** the README paragraph for users, and the manual steps: MI1 `memory processes` lists the top holders with owners; MI2 `memory investigate test` opens a task with the snapshot and starts the investigator; MI3 its `memory stop` of a throwaway windowless `python -c "import time; time.sleep(600)"` started from a Claude session succeeds; MI4 the same on a Notepad window is refused; MI5 `--approved` is refused before a reply and accepted after; MI6 `memory alert` reaches the manager once.
- [ ] **Step 2: Commit**: `docs: memory investigator in the README and the manual test script`.
