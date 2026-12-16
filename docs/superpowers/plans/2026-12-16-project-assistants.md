# Project assistants replace the global manager (step 2 of the project assistant design)

Deskbar task ce8d6e69, a subtask of 51a46445 ("per-repo tasks ... not one manager for all tasks"). Step 1 (projects and
the Inbox's project lines, PR 1408, v2.6.264) gave `TaskProject(Id, Name, Workspaces)` in `AppState.Projects` and the
project line (`TasksWindow.Projects.cs`, `InboxProjects`). This step gives each project its own assistant, which is
the existing manager machinery limited to that project, and retires the single global manager.

## What the user asked for (the brief, condensed)

- One assistant per project: the manager (ManagerActions, ManagerRecord, the manager page) limited to the project's
  tasks; `task overview` and the other board reads filtered to the project's workspaces; the project's own folder.
- It writes the project's short ordered do-next list shown on the project line (`task project-next - --project <name>`).
  He opens it and talks to it from the project line.
- Cost: it sleeps. It wakes only when one of its project's tasks starts needing the user (a question, a merge, a deploy)
  or he writes to it, wakes batched; a fresh conversation each day; no timer, no Monitor, no loop. The 3-hour sweep goes.
- The global manager retires: its bar button and the bar's manager line move to the project lines. Inspector findings
  route to the owning project's assistant.
- The project line gains "What else do I need to do here", which wakes the assistant and shows its answer on the line.
- The assistant nudges stalled sessions of its project (existing `task comment` wake path, never writing to a session)
  and people: a colleague's step as a GitHub issue to their Claude, the user's own steps on the do-next list.

## Key decisions

1. **Folder identity, one root.** Each assistant runs in `<state>\manager\<project id, N format>`. Every existing rule
   that asks `ManagerSession.IsManager(folder, <state>\manager)` already counts a subfolder, so every refusal the
   manager has (no delete, no done, no session forms, comment rules, the Done-only close) applies to every assistant
   with no change in the pipe. A new `ManagerSession.ProjectOf(folder, root, longPath) : Maybe<Guid>` reads the first
   segment under the root; a caller in the root itself (the retired global manager) or in a segment that is no Guid
   maps to no project, and gets no record (its asks fail with NoManager, its overview is the whole board as before).
   "The project's own folder" in the brief is read as this: a folder that belongs to the project and to nothing else
   (a project spans several repositories, so no repository folder is its own).
2. **Records per project.** `AppState.Assistants : IReadOnlyDictionary<Guid, ManagerRecord>` replaces the use of
   `AppState.Manager` (the old key stays readable but nothing writes it; no migration: yesterday's manager conversation
   is not a project's). `WorkspaceManager.SetAssistant(Guid, ManagerRecord)`; a project removed drops its record on the
   next save of projects. `AppState.ProjectNext : IReadOnlyDictionary<Guid, ProjectNext(string Text, DateTimeOffset At)>`
   holds the do-next list, apart from the record so a new day's record does not lose it.
3. **Scoped board.** `TaskProjects.Scope(board, project)` = the tasks whose `WorkspaceId` is one of the project's
   workspaces. `task overview` from an assistant reads the scoped board; `task overview --project <name>` lets anyone
   read one project's. ManagerWakes, the inspector's routing and the do-next fallback use the same scope.
4. **`task project-next - [--project <name>]`.** From an assistant the project is its own (a `--project` naming another
   one is refused); from anyone else `--project` is required. Empty text clears it. The project line draws the
   assistant's text as its do-next block (with its age) in place of Core's fallback list, and falls back to the
   computed list when there is none, or when the assistant's text is from an earlier day.
5. **Wakes (`ManagerWakes.Plan`, rewritten for assistants).** Inputs: the project's record, the scoped board. A wake is
   due when a task of the project newly waits on the user: the set of `(task, kind)` keys where kind is question,
   permission, merge or deploy (InboxProjects' sections, read from the task: `Question`, `AskedPullRequests.AsksMerge`,
   deploy waiting) holds a key the record has not seen (`ManagerRecord.Seen`, a new optional list). Batched by MinGap
   (30 min) from the last wake. Unlike today, a due wake reaches a sleeping assistant: no record today, or yesterday's,
   goes through `ManagerSession.Next` like a page message does (Reuse with /clear, or StartNew), so the day's first
   wake is the day's fresh conversation. Red runs and triage decisions are dropped from the assistants' wakes (they
   are the sessions' and the triage's own business, and the brief limits wakes to what needs the user). Hand-backs are
   a "needs the user" event already counted as a question, so they go too.
6. **What goes:** `ManagerSweep` (the timed sweep) and `ManagerKeeper` (the keeper, which kept the manager running) are
   removed with their settings (`NoKeepManagerRunning` is left in AppState for old files, read by nothing), along with
   the relay (already off). Compaction stays: it only acts on a cold, large conversation and never starts a turn of
   its own.
7. **One `ManagerActions` per project** (`AssistantActions` in the app, a dictionary keyed by project id, kept in step
   with `AppState.Projects`). The class is parameterized: its folder, its record get/set, its name and window title
   ("Deskbar Gepha assistant"), its page id (the project id), its board scope. The shared parts (the GitHub snapshot for
   the inspector, alerts) move to one owner that hands each assistant its share.
8. **Window identity.** `ManagerSession.IsWindow` matches any title `Deskbar <name> assistant · Claude`; the window's
   project comes from the name. The ring, icon, glow and pin keep working for every assistant's window. The terminal
   dock (`ManagerDock`) follows the window of the assistant whose page is open.
9. **UI.**
   - Bar: the Manager button, its dot and the bar's manager line are removed.
   - Project line (`TasksWindow.Projects.cs`): the action row gains `Assistant` (opens the project's assistant page, the
     manager page with the project's name; a dot while its answer is unread) and `What else do I need to do here`
     (sends the fixed message "What else do I need to do here?" to the assistant as a page message; the answer's first
     line shows on the project line like the manager line showed it, and the assistant's question too). The panel's
     manager line (`TasksWindow.Manager.cs`) goes; its content moves to the project line.
   - The manager page (`TasksWindow.ManagerPage.cs`) and its dock show one assistant at a time, the last one opened.
10. **Inspector routing.** `TaskInspection.Find` runs over the whole board once (one GitHub snapshot), and
    `TaskInspection.Route(findings, board, projects)` sends a finding with a task to that task's project, and a finding
    with a repository (red main, unassigned issue) to every project whose tasks work in that repository (by the tasks'
    pull requests and issues), else to nobody. Each assistant's Inspect button inspects its own share. Findings join the
    wake as context, never wake an assistant by themselves (they would wake every project on every scan).
11. **Usage and memory alerts** go to the assistant of the project that holds the investigation's task; with none, the
    task carries the question as it does today with no manager.
12. **Briefing per project.** `ManagerSession.Briefing(shim, projectName)` says it is the assistant for that project,
    that `task overview` is already its project only, that it sleeps and is woken, and adds the duties: write the
    do-next list with `task project-next -` after every wake (short, ordered, naming the user's own steps), nudge a
    stalled session with `task comment <id> -`, file a colleague's step as an issue (`gh issue create --assignee
    <login> --label claude`, body ending `<!-- deskbar:business -->`). `gh issue create` joins its allowed tools. The
    40-line cap stays.

## Split into two pull requests

**PR A, Core and pipe (releases without changing what runs).** Decisions 1 to 5, 10 (Route), 12, and the project line
drawing the assistant's do-next text. The global manager keeps running as today until PR B; `task project-next` and
`task overview --project` work for anyone. Tests in Deskbar.Core.Tests.

**PR B, the app.** Decisions 6 to 9, 11: one ManagerActions per project, the project line's actions, the bar's manager
button and line removed, sweep and keeper removed, inspector routing live. Tests in Deskbar.Windows.Tests updated or
removed with the code they cover.

## Risks

- The page, the dock and the chat source key on `ManagerSession.PageId`; making it per project touches TasksBoard's chat
  source, drafts and permission cards (`PermissionDesk.OfManager` becomes per folder).
- `TaskComment.ManagerAuthor` stays "manager" for every assistant; the comment text already names the project when it
  matters. Changing the author id would touch every reader of reserved authors for little gain.
- Several assistants may start the same day; each start costs a Fable turn. Only a project with something newly
  waiting starts one, so a quiet project costs nothing.

## Revisions after the plan review (2026-12-16)

A review of this plan against the code found these; PR B follows them over the decisions above where they differ.

- **Root and orphans (decision 1).** A caller in the manager folder itself (or a non-id subfolder such as `.claude`) is
  the single manager and keeps its record and the whole board while it exists. A caller in a folder named for a project
  that no longer exists is refused outright (`OrphanedAssistant`), never falls back to the manager's record. Done in PR A.
- **Hand-backs stay a wake (decision 5).** A hand-back has no question; it is the Inbox's WentQuiet section. The wake
  keys include it, or stalled sessions are never nudged by themselves.
- **Wake keys by content, not by kind (decision 5).** One key per task and the content it waits with (as
  `ManagerWakes.RelayKey` does for questions), so a question turning into a merge ask, or a set-aside question restored,
  is not a second wake. The seen keys live beside `ProjectNext` (per project, not per day's record), are seeded from the
  current board with no wake the first time a project is seen, and pruned only for tasks that closed or changed content.
  A permission ask comes from PermissionDesk, so the planner takes it as an input. Starts respect the usage pace
  (`StopsAutomaticWork`) like wakes do, and first starts are serialised, one assistant at a time.
- **Inspector findings (decision 10).** Findings with a task route to the task's project and ride with the next wake, and
  a Stuck, HeldWake or MergedUnfinished finding counts as a wake key of its own (it is a stall the assistant should
  nudge), batched by the same gap. `Finding` gains a structured repository for the repo-level kinds.
- **Window identity (decision 8).** The title carries the project's short id, not only its name, so a rename keeps the
  window's ring, pin and icon, and per-project checks (in front, seen, unclaimed restart) compare the exact title.
- **Singletons the plan missed**, to change in PR B: `App.ManagerChatSource`, `ManagerInFront`, the foreground "seen"
  check, `RestartIfUnclaimed`'s window check, TasksBoard's manager messages and repaint signature, the usage
  investigation's manager label, `-n`/`--remote-control` names (one phone entry per assistant, accepted), the pipe's
  `task manager [compact|clear|inspect]` (gains `--project`), the `ManagerAlert` seam, PermissionDesk's `manager` bool.
  `WakeReason.ManagerSweep` stays readable in old ledgers.
- **Retiring the root.** PR B stops the stored `AppState.Manager` job once, so yesterday's global manager does not keep
  running on the phone.
- **PR A leaves `ManagerWakes.Plan` and `Briefing(shim)` untouched**: the global manager runs on them until PR B.
