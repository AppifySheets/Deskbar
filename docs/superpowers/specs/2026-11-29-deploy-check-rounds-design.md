# Deploy checks by a short session per round

[Deskbar task c423da8b](https://deskbar.app/task#c423da8b-3dd3-4883-abab-0ba4832bc560), a subtask of the 64% limit
investigation ([Deskbar task a7604100](https://deskbar.app/task#a7604100-d3ba-4db0-9d56-e5d874bf307f)). Status: design, not built,
recommended to park (see the next section).

## Rechecked against main, 2026-11-29 afternoon

Two changes landed after this design was written, and they take most of its saving:

- Deploy recipes (`f8c5e236`) check a version page with no session at all.
- A message's wake now compacts a big, cold session first (`93a1157c`), deploy checks included. The trace shows ten
  sessions compacted between 13:33 and 13:45, from 186K to 347K tokens down to 15K to 20K each. So only a session's
  first cold wake pays for its whole conversation (once, on Sonnet); every later deploy check resumes about 17K.

What the round would still save: that first Sonnet read of each big session, and bursts where several tasks of one
repository come due together (five iam.ge tasks at 09:58). How much that is on the five-hour meter depends on how it
weighs Sonnet against Haiku, which is not measured. Against that, the round brings a session kind with its own
carve-outs, a new command and a 15-minute lifecycle.

Found while rechecking, and separate from rounds: a deploy check on a session that "only has a lapsed inbox" is
skipped (`CommentWaker`), three times today, two of the four checks since 13:33. Those tasks are not checked at all.
That hole is worth fixing whatever happens to this design.

## Why

A task that waits on the user for a deploy is checked on DeployWaits' schedule: 15 minutes after the ask, then 30
minutes later, then 60, then every 2 hours. Each check today resumes the task's own session with
`SessionBriefing.DeployCheck`, delivered by `CommentWaker`. That session is the one that wrote the change, usually a
200K to 500K token conversation, and its prompt cache has expired by the time the check comes. So each check resends
the whole conversation to read one version number, about $2 to $4 of the limit's equivalent. On the morning of
2026-11-29, seven of the limit resumes were sessions cut off in such a check or in a pull request watch nudge.

The user chose the shape on 2026-11-29: a fresh, short-lived session per round of checks. One permanent checker would
grow its own big context and lose its cache between checks. One session per check would pay the start-up cost (about
80K tokens of CLAUDE.md, hooks and skills, measured on the parent task) once per check instead of once per round.

## Where it sits

The sibling task [Deskbar task 30a1e404](https://deskbar.app/task#30a1e404-1a17-487b-8deb-dd6697cf28b6) adds deploy
recipes: a session leaves Deskbar a URL whose body carries the running commit, and Deskbar compares it with no session
at all. The two sessions agreed this seam:

- A task with a live recipe is left out of `DeployWaits.WaitsOnDeploy`, so no round ever sees it.
- A recipe that breaks (no answer for an hour, no commit in the body, no match after 24 hours) is dropped and leaves a
  persisted reason on the task (`TaskItem.DeployRecipe`, State `Dropped(At, Reason)`). A dropped recipe makes the task
  wait in DeployWaits even with no deploy question, its slots counted from the drop, and so it goes into the next round.
  It never goes straight to its own session.
- Only a round wakes a task's own session, and only when the round reports a problem.

Deskbar's own repository stays as it is: Deskbar checks its running build itself (`selfChecked`), and no round is
started for it.

## What a round is

On each poll, `DeployWaits.Step` names the tasks whose check slot is due, as today. Instead of one wake per task, the
due tasks are grouped by repository (`ClaudeStart.RepoOf` of the folder of the task's latest session, so a worktree
counts as its repo), and one round session starts per repository. It runs in the repository's own folder, so it has
that repo's CLAUDE.md and skills: the iam.ge repos read their logs with their own skills, and that knowledge is exactly
what a deploy check needs.

A task also joins a round when its next slot is less than 10 minutes away, so checks that come due close together share
one start-up cost instead of paying it twice.

The round starts through `ClaudeSessions.Start`'s path, as a capped start: it takes one slot of the cap like any start
Deskbar makes, and waits behind the cap when it is full. No round starts while the usage limit is reached. The slots
just wait, as today's checks do.

The model is Haiku, set by a new `claude-deploy-check-model` setting (pipe command, no Manage UI) so it can move to
Sonnet without a release if Haiku turns out not to be reliable enough.

## What the round session reads

One first message, written by a new `SessionBriefing.DeployRound`, with a fixed opening Deskbar recognises. Per task:

- the task's id, title and the first lines of its description
- its question (the deploy hand-over) and its status line
- each merged pull request's link, merge commit and merge time, and anything already reported deployed
- the original session's last message, cut to about 1,500 characters. That message usually says where the change runs
  and what to look for ("once app.iam.ge/version shows f1dab20 ..."), so the checker does not start blind. Deskbar reads
  it from the transcript it already knows (`TaskSession` has the transcript path), without resuming anything.
- the recipe's dropped reason, when the task fell back from a recipe ("the recipe at https://app.iam.ge/version stopped
  answering an hour ago")

And the rules: check each task where its change runs (logs, health page, version endpoint, deploy output), report one
result per task with the command below, change nothing else on any task, and end.

## How it reports

One new command, so a small model has one thing to get right per task instead of a sequence of three:

    deskbar.cmd task check <task id> deployed|nothing|unknown|not-yet|problem - --session <round session id>

with the evidence or reason on stdin. Deskbar accepts it only from a session it started as a round, and only for a task
in that round. Deskbar then does the bookkeeping itself:

| Result | What Deskbar does |
| --- | --- |
| `deployed` | `MarkDeployed` with the evidence. On a deploy hand-over (`QuestionIsDeploy`), that settles the question. On a hand-over, or on a task with no open question (a dropped recipe on an auto-deploy), Deskbar then marks the task done and stops its idle session, the order the briefing asks of a session today. On a plain question that only mentions a deploy, only the deploy is recorded and the question stays with the user. |
| `nothing` | As `deployed`, with "nothing to deploy" and the reason as the note. |
| `unknown` | `MarkDeployUnknown` with the reason. The task shows "Can't check the deploy" and is done on a hand-over, as above. |
| `not-yet` | Nothing on the task. The next slot comes as today. |
| `problem` | The task's own session is woken once, through `CommentWaker` as today's check is, with the round's finding in the message: "the deploy check found app.iam.ge still on 4c2a1b0 three hours after the merge, and errors in the log since 10:12". This is the only road that resumes the big session. |

The done step closes the gap a plain report would leave. After `MarkDeployed` settles a hand-over, the task goes back to
In progress and Claude's. Its own session is idle, so 15 minutes later the stalled ask would wake that very session to
ask what it is waiting on, which is the cost this design removes.

The status line is set to `deployed: <evidence, cut>` on done, replacing the stale "waiting for the redeploy" line. When
the original session left a "try this" hint, it is in the question or the status line, so the round brief tells the
checker to keep it after the evidence.

## How the round ends

A round ends when every task in it has a result, or after 15 minutes, whichever comes first. Deskbar then runs
`claude stop` on it. A task with no result when the round ends gets nothing and is checked again at its next slot.

When a task's checks return no result in three rounds running (the checker failed, hit an error, or never reported),
it falls back once to today's road: its own session is woken with `SessionBriefing.DeployCheck`. If that session has
ended, the task gets a Deskbar line in its thread saying the check could not be made, and the question stays with the
user.

## A woken session is compacted first

The two roads above that wake the task's own session (a `problem` report, and the three-rounds fallback) resume it
through `CommentWaker` and `ClaudeSessions.ResumeWith`. Compaction before a resume
([Deskbar #759](https://github.com/AppifySheets/Deskbar/pull/759), in 2.6.102) runs only in the keeper's queue
(`ClaudeSessions.Wake`); `ResumeWith` goes straight to `WakeNow` and is not compacted. #759 left comments and clicks out
on purpose, because a person waits on them, and left deploy-check wakes to this task.

Nobody waits on these two wakes, so they take the same rule, `ResumeCompaction` (last call over an hour ago, 150K tokens
or more, a model at least twice Sonnet's input price): the session is compacted with `claude -p --resume <id> /compact
--model sonnet` before the resume, and a compaction that fails or times out still lets the resume go. #759 measured a
202K conversation compacted for $0.44, against $1.62 for the cold first call on Opus 5.5 and $3.24 on Fable 5.2. The
round's finding goes in the wake's message, so what the summary drops about the deploy is given back.

The inbox road (a session that is still running, with a live waiter) is not compacted: #759 compacts only a session
that is not running, and compacting one that is would mean stopping it first. Not measured; left as it is today.

## The round session is not a task session

A round has no task. Several places treat a session without a task as something to adopt or brief, so the round is
kept out of them the way the manager is:

- SessionStart and UserPromptSubmit: a session whose first prompt opens with the round's opening, or whose id Deskbar
  recorded at start (`claude --bg` prints the short id), gets no offer to join or create a task and no prompt reminders.
- The keeper (`KeeperView`): never adopted, never resumed after a usage limit cuts it off. The next slot starts a
  fresh round.
- The Stop hook's parked and set-aside nudges need a task, so they already pass it by.
- The bar's Claude tile and the working/idle lists: it counts in the cap while it runs, and is not shown as a task.

Deskbar keeps the rounds in flight in memory only. A Deskbar restart forgets them; the open round runs to its own end or
its 15 minutes, and a report it sends after the restart is refused because the round is unknown, which is harmless: the
next slot checks again.

## When the user nudges a task waiting on a deploy

The user's own comment, or a press of Reevaluate, stays what it is today: the user's act, delivered to the task's own
session at once (`ByUser`), held neither by the cap nor by the usage limit, and not compacted, because #759 leaves out
anything a person waits on. The comment may say more than "I deployed", so it goes to the session that knows the change.
The cost is the cold resume, as today. While that session works, the rounds skip the task (the busy rule), so the two
never check the same deploy at once.

For the cheap version of the same nudge, the task's menu gets "Check the deploy now" on a task that waits on a deploy,
with a pipe twin `task check-deploy <id>`. It starts a round at once for that task (and takes along any other task of
the same repository whose slot is less than 10 minutes away), under the cap like any round. It does not move the
task's schedule: the next slot comes when it would have.

## What changes in today's rules

- WHO IS WOKEN drops "with a LIVE session". A task whose session has ended was left alone because resuming a dead session
  every two hours cost too much. A round costs a few cents, so the iam.ge case that started DeployWaits (a session that
  ended while the user deployed) is now checked too.
- "None of its sessions busy" stays: a busy session may be checking the deploy itself.
- The schedule (15, 30, 60, then every 2 hours, from the ask) stays.
- A setting turns rounds off (`claude-deploy-check-rounds off`), which brings back today's wake of the task's own
  session. It exists for the first weeks, in case Haiku's reports turn out wrong.

## Cost

Measured on the parent task: a fresh session sends about 80K tokens before it does anything. On Haiku that is a few
cents per round. Each check inside it is a few small tool calls. The first live rounds write one trace line each with
the round's tokens and dollars from its transcript, so the claim is checked before the setting's default is trusted.
Splitting a round's cost over its tasks in `task costs` is left for later.

## Out of scope

- Pull request watch nudges (`WatchNudge`) also wake big sessions and were among the morning's seven. They need their
  own design: a watch nudge often asks for real work on the change (a conflict, a failed run), which a checker cannot do.
- Deploy recipes, in [Deskbar task 30a1e404](https://deskbar.app/task#30a1e404-1a17-487b-8deb-dd6697cf28b6).
- Compacting a big session before it is resumed, in [Deskbar task c14566d4](https://deskbar.app/task#c14566d4-3b28-49b6-aee4-294fdbec2bcc).

## How it is built and tested

- Core, pure and tested: `DeployRounds.Plan` (the due tasks, the 10-minute pull-forward, grouping by repository, the
  three-strikes fallback, rounds in flight), `SessionBriefing.DeployRound`, and the `task check` command's rules on
  `TaskBoard` (which results settle, which mark done).
- App: the round's start, end and stop beside `RecurringRunner`, the keeper and hook carve-outs, the trace line.
- Before building the carve-out, one measurement: whether the SessionStart hook of a `claude --bg` session can be told
  apart in time (by the recorded id, or only from the first prompt). The design does not depend on which.
- One pull request. It changes `src/`, so it gets a `## Release notes` section.
