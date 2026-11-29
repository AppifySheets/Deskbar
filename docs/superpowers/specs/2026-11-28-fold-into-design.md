# Fold a new task into work already being built

Date: 2026-11-28. [Deskbar task c82d2d6c](https://deskbar.app/task#c82d2d6c-5dba-4fc0-b123-61eded4c724a). Related:
task 64cb52ab (task links, `docs/superpowers/specs/2026-11-25-task-links-design.md`) and task c8e6967d (the repo watch,
`docs/superpowers/specs/2026-11-27-repo-watcher-design.md`).

## What shipped (2026-11-29)

After reading this design and its plan, Petre asked whether it would be less effort for the AI, then chose the smaller
road: "B first, A later", then "or b only, if it's simpler and does most saving". So **approach B shipped, not A**, and
with no new command: a session folds its task by closing it as a duplicate (`task duplicate-of`) of a task that is in
progress, and Deskbar gives the closed task's brief to that task's session (`TaskService.TellTheBuilder`,
`SessionBriefing.FoldedIn`). The rule in "Who decides" is in the skill text (`ClaudeSkill`). The hand-back is
`task reopen`, a comment saying why, and `task start`. The rest of this document, and the plan beside it, describe A,
which is parked. The same day Petre asked for the manager to do the matching when a task is added (follow-up task
35c5ad62); the manager's overview got each task's pull request state for that.

## Why

Petre's words: "when new tasks are added, check if something is already being built that could accomodate a new task
and then add the new task to that one to avoid overtesting and many small prs".

He live-tests every pull request. Two tasks that touch the same screen, built as two pull requests, cost him two builds
to try, two merges and two releases, and the second one often has to be rebased over the first. Built as one, they
cost one of each.

Today a session that starts on a new task reads `task list`, and the only things it can do with what it finds are
`task relate` and `task duplicate-of`. Nothing lets it hand its work to the session already building something nearby.

## What Petre decided

1. **Approach A** (asked 2026-11-28, answered "a"): the fold is a command Deskbar tracks, not a briefing habit and not a
   check Deskbar runs on every added task.
2. Asked "what will determine if this should go into another task? something has to decide": answered with the rule in
   "Who decides" below. Deskbar narrows the candidates by fixed rules; the new task's session judges the fit; the host's
   session can hand the task back.

## Approaches

- **A. Fold, tracked by Deskbar (picked).** A session command folds its own task into another task still being built;
  Deskbar delivers the brief to that task's session, and the folded task follows the host's pull requests to merged,
  deployed and done.
- **B. Briefing only.** Same judgement, no state: the session relates the two tasks, messages the other session and
  stops. Dropped: the folded task never learns its work shipped, so it sits stale until Petre closes it by hand.
- **C. Deskbar decides when a task is added** (the manager or a per-repo session checks each new task). Dropped: a model
  run per added task, and the judge has less context than the session that will do the work. Backlog tasks nobody has
  started are not checked under A until a session starts on them; that is accepted.

## Goals, non-goals, anti-goals

- Goal: one pull request and one round of live testing where two tasks touch the same thing.
- Goal: the folded task stays visible and truthful: it says where its work is being built and finishes when the host
  finishes, without Petre closing it by hand early.
- Non-goal: merging tasks. Both tasks stay; Petre closes each after trying it, as today.
- Non-goal: folding across repositories, or into work already merged.
- Anti-goal: a pull request Petre is already testing growing under him. Folding into a task that waits on him is refused.
- Anti-goal: a host session's pull request swelling into a grab bag. Size is part of the judgement, and the host can say
  no.

## Who decides

**Deskbar narrows, by fixed rules.** A task is a fold candidate for a session's task only when all hold:

- it is open and not Done, and not waiting on Petre (no question pending, of any kind);
- it is Claude's, and a session of it has a transcript (so the brief can reach someone, by inbox or resume);
- none of its pull requests is merged (still being built; a task with no pull request yet is a candidate);
- it is not itself folded into another task;
- it is not a recurring task;
- it is in the same repository as the session's task: `ClaudeStart.RepoOf` of a session folder on each side (the folder
  with any `\.claude\worktrees\<name>` suffix cut off, as `RepoWorkspace` already uses it). Two clones of one
  repository count as two; that is accepted (my call: no git-remote reading for this).

Merged state is not on the board: it lives in `TaskService` (its GitHub arrivals). The service computes "any of the
candidate's pull requests merged" and passes it in; note this differs from `TaskService.Merged`, which means every one.

**The new task's session judges** and folds only when both hold:

1. **Overlap.** Its change lands in code or a screen the candidate's pull request already touches (it reads the PR's
   changed files, `gh pr diff <n> --name-only`), or it fixes or adjusts that feature before it ships. The test: would
   Petre check both in the same sitting.
2. **Size.** It fits as part of that pull request: it needs no design of its own and does not double what is tested.

Unclear on either means it builds on its own and relates the two tasks, as today.

**The host's session can refuse.** It reads the brief before building it. If the work does not fit, it hands the task
back with `task unfold`, which starts a session on the folded task so it is built on its own.

## The link

- `TaskItem.FoldedInto: Maybe<Guid>`, an optional field of tasks.json version 2 (`foldedInto`), written only while set,
  as `duplicateOf` is. An older build drops it on its next save, which costs the link and never a task.
- The host lists its folded tasks from the links pointing at it (`TaskBoard.FoldedOf(host)`), like `DuplicatesOf`, so
  nothing is kept in step on the host.
- Folding also relates nothing: the fold is the link. `TaskLinks` gains `FoldedInto` and `Folded`, so the join reply,
  `task family`, the start briefing's links block and the panel all get it from one place.
- Deleting the host clears `FoldedInto` on its folded tasks (as Delete does for duplicates); those tasks go back to the
  backlog unassigned, as they were before a session took them.
- Closing the host: folded tasks that are Done keep their link and stay Done (Petre closes tasks one at a time after
  trying them, and may close the host first). Folded tasks not Done yet are unfolded (link cleared, the pull requests
  and deployed reports copied from the host removed, back to backlog), since nothing will build them now. They take the unfold road below: the
  session that folded each one gets it back (the keeper would resume that session anyway).

## Commands

    task fold-into <host-id> --session   the session's own task folds into <host-id> (refusals below)
    task unfold <id> --session           the host's session hands a folded task back; a session starts on it
    task unfold <id>                     Petre's: the same, from the panel or the pipe
    task fold-candidates --session       the candidates for the session's own task, one line each, with PR links

`task list` prints `foldedInto` ({id, title} or null) and `folded` (ids). Every command goes into `ControlUsage`.

### fold-into: what it refuses

An unknown host; the task itself; a host that is folded (no chains; fold into its host instead, which the refusal
names); any rule in "Who decides" the host breaks; a task that has subtasks or a parent; a task that already has a pull
request of its own (its work is already a separate PR). Each refusal says which rule, so the session can go ahead on
its own.

### fold-into: what it does

1. Sets `FoldedInto`, sets the folded task's status line to "Built with <host title>", keeps it In progress and Claude's.
2. Copies the host's pull requests onto the folded task (`PullRequests`), so the PR chip, search by PR number and
   delivery state work unchanged.
3. Delivers the brief to the host's session: the folded task's id, title, description (with picture paths expanded, as
   the session's own task gets them), its thread so far, and what is expected (below). It goes through the watch-nudge
   road (`TaskService.SendWatchNudge`, carried by `CommentWaker`), so a running session gets it in its inbox and an idle
   one is resumed. If the host has no session that can take it after all, the fold is refused instead (checked before
   anything changes).
4. Replies to the folding session with what it must do next: stop working on the task, and end its turn. A background
   session is stopped by Deskbar as a Done task's is; a terminal or VS Code one stays open with nothing to do. Its
   record stays on the folded task (the links block shows its transcript to the host), but no Deskbar road wakes it
   while the task is folded (see "One road to the builder").
5. The brief is not quiet: the folded task's thread gets one Deskbar line, "Sent to the session building <host title>".
   Delivery is asynchronous (`CommentWaker` picks the road after the pipe has replied), so the advance check can only
   be that a host session has a transcript. If the road turns out to be `Nothing`, or `StillDue` drops it because the
   host went Done or closed meanwhile, Deskbar unfolds the task and starts a session on it, with a thread line saying
   so (my call: a fold that reached nobody must not leave the task stranded).

### unfold: what it does

Clears `FoldedInto`, removes from the folded task the pull requests and deployed reports that came from the host,
clears the status line, and gets a session going on it. If the session that folded it is still around (running, or
with a transcript to resume), that session gets a message through the usual road (inbox, or resume), saying the host
handed the task back and why: it already knows the task, and starting a second session beside a live one puts two on
one task (my call). Only when it cannot be reached is a new session started, the subtask way (in the host's repository,
briefed with the host's context through the links block). Allowed on any folded task not yet Done, by the host's
session or by Petre.

## The folded task follows its host

All in `TaskBoard`, where each host change is made, so there is one place:

- `AddPullRequest` on the host also adds the pull request to each folded task.
- `MarkDeployed` and `MarkDeployUnknown` on the host apply the same report to each folded task.
- `MarkDone` on the host marks each folded task Done too, with the host's deployed reports. The folded task then sits
  in "Waiting on you" with the host, and Petre closes each after trying it.
- Done passes on whichever way the host becomes Done (`MarkDone`, or a status set by hand). The way back passes on too:
  when the host leaves Done for an open status (a rejoin, a "not done yet" round, a status by hand), its Done folded
  tasks go back to In progress with it. Recurring tasks cannot be hosts, so `ClearRepeat` never applies.

### One road to the builder

Rather than an exclusion per feature, one rule: **while a task is folded, every Deskbar road that would reach the
task's own sessions reaches the host's instead, or nothing.** One function, `TaskBoard.BuilderOf(task)` (the host when
folded, else the task), is used at the choke points:

- `CommentWaker`: a comment Petre writes on a folded task goes to the host's session, since it is doing the work.
  Watch nudges, deploy notices and deploy checks about a folded task are dropped: the host gets its own for the same
  pull requests.
- `SessionKeeper`: never resumes or keeps a folded task's own session (otherwise the background session just stopped
  would be resumed within minutes, since the task is open and not Done).
- `StalledTasks`, `RepoWatch.Flying`, `DeployNotices`, the session cap and the usage-limit resume skip folded tasks.

The builder audits every caller of a task's `Sessions` that starts, resumes or messages a session, and routes each
through `BuilderOf` or skips folded tasks; the list above is what a first read found, not a closed list.

## What the host session reads

- The brief, when the fold happens (above). It ends with what is expected: build it into your pull request unless it
  does not fit (then `task unfold <id> --session`); give its change a line in the pull request's `## Release notes`;
  name it in your merge question with what to try for it; do not run `task done` on it, it follows yours.
- Its prompt line, while it has folded tasks, carries one short suffix naming them by id prefix, so the obligation
  survives a long session.
- The links block of its start briefing (after a resume) lists them under "Folded into this task:".

## What the new task's session reads

The start briefing's links paragraph gains the fold, in as few characters as possible: the briefing sits within about
10 characters of its cap in its worst case (`SessionBriefingTests`, the comment above `Commands`). The worst case is a
session with no task and fifty offered tasks; the fold line belongs to the part a session WITH a task gets, so the
builder may move it there or cut elsewhere, and must keep the test green. The fuller rule ("Who decides") goes in the
skill's related-tasks section (`ClaudeSkill`), which has no such cap.

## The tasks panel

- The thread of a folded task shows "Built with <host title>", clickable, with a cross that unfolds (Petre's unfold).
- The host's thread shows "Includes <title>" for each folded task, clickable.
- A folded task's line shows "Built with <host title>" as its status words, as a closed duplicate's says "Duplicate of".
- No menu item to fold by hand in this change. Petre can say so in a comment and the session folds; a picker like
  "Duplicate of…" can follow if he wants one.

## Left to the builder

- The exact wording of the brief, the refusals, the prompt-line suffix and the briefing line, within the cap.
- Whether the brief is a new `Delivery` subject or the watch-nudge text (the new subject needs its opening string in
  the lists at the top of `SessionBriefing`, so the wake is not taken for a task title).
- Tests: board rules (fold, refusals, follow on PR, deployed, done, delete, close, unfold), JSON round trip, briefing
  length, the dispatch and usage list, and the panel's link kinds.
- A manual test script section (FI1 onward) for Petre's live try.
