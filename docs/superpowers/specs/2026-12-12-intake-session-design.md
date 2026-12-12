# Intake session: an ask with no home yet

Task a9fee2c1, 2026-12-12. Related: c9eaf195 (voice notes into tasks).

## Intent

Petre sometimes has an ask that is not about the workspace in front of him, or that has no
home yet. Today he has to pick a workspace on the add box's chip before he types, and if he
picks "none" the task is free: Start Claude has no folder to guess, so he gets a folder pick
list, and triage (which only compares a task with its own workspace's tasks) never looks at it.

He wants to type (later: speak) the ask without deciding where it goes, and have a session
work that out: ask him what it needs to know, find the workspace and repo, and put the task
there.

## Goals

- A chip entry, "Sort it out", next to "none" in the add box's workspace menu.
- Enter on that target adds the task and starts an intake session at once, with no folder
  pick list.
- The intake session runs outside every repo, asks Petre questions through the task, decides
  the workspace and the repo, moves the task, starts a fresh session for it in that repo and
  ends.
- The fresh session starts like any task session in that repo: it sees the task's title,
  description and thread, so whatever the intake learned is there.

## Non-goals

- The intake session does not do the work, not even a small part of it (Petre: "File it, then
  hand off").
- No new virtual desktop. "Workspace" in the original ask means the chip entry.
- The mic, the live level sign, the transcript and the screen frames belong to c9eaf195. This
  design only needs a recorded note to leave its transcript and frames on the task, whatever
  chip is picked.
- The manager is untouched and does not take asks on (option B, rejected).

## Anti-goals

- An intake session that edits a repo, opens a branch or a pull request.
- An intake that guesses silently when it is not sure. When two workspaces fit, it asks.
- Holding Petre's ask up: an intake must not queue behind another intake or the manager.

## Approaches considered

- **A, its own intake session (picked).** A short task session per ask in a scratch folder
  under the state dir, like the manager's. Two asks run in parallel, the context stays small,
  and it can ask questions.
- **B, the manager files it.** No new session kind, but the manager is one long Fable session:
  asks queue behind its other work and every intake grows its context.
- **C, triage across all workspaces.** The cheap Sonnet pass, widened to every workspace. The
  cheapest, but it cannot ask anything, and Petre wants to be asked.

## The design

1. **Chip.** `WorkspaceChipMenu.Entries` gains a "Sort it out" entry after "none". It sets the
   add target to a new value meaning "intake" (not a workspace id). The placeholder reads
   "Add, and Claude sorts out where…". The chip remembers the pick like any other.
2. **Adding.** A task added with that target is created free (`WorkspaceId` none) and flagged
   as waiting for intake, so the board can say so on the line ("sorting out"). Enter starts the
   intake session at once; Shift+Enter keeps its multiline meaning.
3. **The intake folder.** `<state dir>\intake`, created and trusted on first use, the same way
   `ManagerSession.FolderIn` makes `<state dir>\manager`. It holds a `CLAUDE.md` written by
   Deskbar on each start (the intake briefing), so the briefing is not a long command line.
4. **The intake briefing** tells the session to:
   - read the task, including images and any transcript and frames;
   - list workspaces and their repos (`deskbar workspaces`, plus a new `task repos` or the
     existing RepoWorkspace data exposed over the pipe, the plan decides which) and the open
     tasks of the likely workspaces, to spot a duplicate or a parent;
   - ask Petre through `task ask` only when the workspace or repo is unclear, or the ask itself
     is too vague to hand on; with buttons when the choice has names;
   - write what it learned into the task's brief, so the next session starts informed;
   - run `task hand-off` (below), then end. If the ask is a duplicate or a subtask, link it
     instead and start nothing.
   - never edit files, never run git, never build.
5. **Model.** Sonnet: the job is reading lists and asking, not code. The plan checks
   `task start --model` covers it.
6. **The intake joins the task as a session**, so `task ask`, answers, wakes and the usage
   pacing all work as they do for any task session. Three places learn the intake folder
   (builder check, 2026-12-12):
   - `ClaudeStart.Folders` skips it, both as the task's own newest session folder and as a
     guess offered to other free tasks;
   - the SessionStart hook sees the intake folder and gives the intake briefing in place of
     the task-session one, which would tell it to do the work;
   - triage skips a task while an intake holds it.
7. **Handing off is one new verb**, `task hand-off <workspace> --folder <repo> --session <id>`,
   with a pipe twin. Deskbar moves the task, detaches the intake session from it (so the
   "a running session holds this task" guards in `TaskStart` and `ClaudeSessions.Start` do not
   refuse, and the new session does not stand down on join), then starts the repo session
   through the normal start path. The intake session ends after the verb returns.
8. **Queueing.** Both the intake start and the hand-off start go through the normal capped
   start path (free slot, usage reserve, login). "Must not queue" means no ask waits behind
   another ask or the manager in one shared session; it does not mean skipping the usage
   pacing. My call.
9. **When the intake fails.** If the intake session ends, or is stopped, without a hand-off,
   Deskbar drops the intake mark: the task stays free, triage sees it again, and the line's
   menu offers "Sort it out again". An unanswered intake question simply waits, like any
   task's question. My call.
10. **Triage.** A task held by an intake is skipped by triage: the intake does that job, with
   every workspace in view.

## Constraints

- Control pipe rule (CLAUDE.md): every menu command has a remote twin. The chip's new target
  needs `task new --intake` so a session or a script can do the same.
- The intake folder lives under the state dir, so `DESKBAR_APPDATA` covers dev builds.

## Left to the builder

- Where the "waiting for intake" flag lives (a field on `TaskItem`, or derived from the
  intake folder being the task's only session folder).
- The exact list command for workspaces and their repos.
- The line's wording while an intake runs.
