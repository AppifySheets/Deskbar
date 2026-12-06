# Finished tasks clean up after themselves: design

Deskbar task f3a15645, 2026-12-05.

## Why

Petre: "when a task is done, let it clean up after itself", then "it should also clean up any previous work that's
already merged and may have been left behind", "like worktrees and started processes", "maybe a single cleanup for all
tasks, you tell me". He picked approach A below, then narrowed it: "i think only closed tasks should be cleared".
So a Done task keeps its worktree until Petre closes it, since Done is where he tries the change.

Every task's session makes a git worktree under `<repo>\.claude\worktrees\<topic>` and nothing ever removes it. Each
one carries its own bin, obj and node_modules, so C: fills every few days and Petre asks for a hand cleanup (10-26,
11-01, 11-04, 11-07, 12-04; the 12-04 one removed 430 of 469 Deskbar worktrees). By the next morning there were 71
again.

Measured on 12-05 before designing: no process of a finished task was running. Job 5 in `ClaudeSessions` already
`claude stop`s a Done or Closed task's idle session, and Serena, test hosts and build nodes are children of a live
`claude.exe`, so they go with it. Processes only matter here as something still running from a worktree that is about
to be removed.

## Goals

- A worktree that a finished task left behind is removed, with its local branch, without anyone asking.
- Leftovers from earlier work go the same way: worktrees no task owns, and those of tasks closed long ago.
- Nothing that holds real work is ever removed. When in doubt, keep it and say why.
- No Claude session and no tokens: Deskbar applies fixed rules itself.
- Any repo a task has worked in, on any machine Deskbar runs on, not just Deskbar's own repo.

## Non-goals

- Remote branches. GitHub deletes them on merge.
- `%TEMP%`, `.nuget` and other caches. In particular `%TEMP%\claude` is never touched: live sessions keep working
  files there, and clearing it on 11-04 destroyed another session's report.
- Closing a task's window ([Deskbar-reports #26](https://github.com/AppifySheets/Deskbar-reports/issues/26), task
  7ffc0968). That is a separate question and stays separate.
- A finished session that `claude stop` cannot stop (task 63f7757d).

## Anti-goals (what would make this a failure even if it works)

- Removing a worktree a session still works in, or one with uncommitted or unmerged work.
- Ending a program Petre is using, such as a Deskbar test build he runs from a worktree.
- Noise: a chat line for every leftover, or a question each time.

## Approaches

- A, picked: Deskbar sweeps by itself when a finished task's session is stopped, and every few hours, by the rules
  below. Free to run, and it covers old leftovers too. Its limit is that it cannot judge the unclear cases. It keeps
  them and lists them.
- B: Deskbar starts a Claude cleanup task when worktrees pile up or C: runs low. It handles unclear cases, but costs a
  session each time, and this kind of judgement call is what wiped `%TEMP%\claude`.
- C: each session removes its own worktree when it marks its task done. Cheapest, but sessions that die or are stopped
  leave theirs behind, and it never reaches old leftovers.

## The sweep

### When it runs

- When a task is closed, for that task's repos.
- After a Closed task's session stop succeeds (`ClaudeSessions.Stop`, the "Stopped, since the task is finished"
  path), for that task's repos. A task closed while its session still runs keeps the worktree until that stop.
- Every 6 hours, and once 10 minutes after Deskbar starts, for every known repo.
- `deskbar.cmd cleanup` starts one now in the background and answers at once (the control pipe serves one client at a time
  with a 10 s timeout, so it must not wait for a sweep). `cleanup --dry-run` starts one that only judges. `cleanup report`
  prints the last finished sweep's report with its time (or "a sweep is running since HH:mm", or "no sweep has finished yet").
- One sweep at a time, off the UI thread. A trigger that comes in while one runs is folded into a single follow-up
  sweep, not queued.
- `deskbar.cmd worktree-cleanup on|off` switches it, stored as `AppState.NoWorktreeCleanup` (an opt-out, so it is on
  by default and old state files read as on). No Manage box in this change: a visible control needs a mockup first.

### Which repos

The distinct `ClaudeStart.RepoOf` of every task session's folder, closed tasks included (as `RepoWorkspace` does), plus
the repo of every worktree path found in transcripts (below). A repo is skipped unless the folder exists and
`git rev-parse --git-common-dir` answers.

### Which worktrees are candidates

From `git worktree list --porcelain`, only entries whose path is under `<repo>\.claude\worktrees\`. Never the main
checkout, never a path git does not list, never a worktree git reports as `locked`, and never the folder Deskbar's own
exe runs from.

### Who owns a worktree

Transcript lines carry a `cwd` field (measured: the transcript of a session that entered a worktree has hundreds of
lines with the worktree path and a few with the repo root). For each task session, Deskbar reads the `cwd` values of
its transcript (`ClaudeSessions.TranscriptOf`) and keeps those under `.claude\worktrees`. A session worked in a
worktree when that worktree is its last worktree `cwd` or has at least 10 of its lines. A session that only looked
into another worktree (a reviewer, the manager, an inventory) does not own it, so a long-lived open task cannot pin
worktrees it merely read (my call). A session whose recorded folder is itself a worktree (one started there, as the
SessionStart hook records it) owns that worktree too. That gives a map from worktree path to tasks. It is cached per transcript by length and write time, so a transcript is only read again
after it changes. A worktree in no transcript of any task has no owner.

### When a candidate is removed

All of these must hold, and each check that fails becomes the reason it is kept:

1. Every owning task is Closed (Petre: "only closed tasks should be cleared"). A Done task keeps its worktree until he
   closes it, and so does a recurring task, which is never closed between runs. Below, "finished owner" means a Closed
   one.
2. Nobody else is at it. No session that `claude agents --json` lists WITH a process has its `cwd` there (a listed
   row without a process is a stopped or finished session and does not count, my call). And for the last 12 hours,
   no transcript in its project folder (`ClaudeTranscript.Encode` of the path) was written except by its finished
   owners' own sessions, which have been stopped by then. For a worktree with no owner, its reflog
   (`<git-common-dir>\worktrees\<id>\logs\HEAD`) must not have moved in 12 hours either. The owners' own activity is
   left out on purpose: `SessionKeeper.StopAfter` stops a Done task's session about a minute after its last write, so
   a 12-hour rule on it would make the stop trigger keep everything (builder check). The git `index` write time is not
   used: any `git status` refreshes it.
3. No real uncommitted changes. `git status --porcelain` with machine-written paths filtered out: `.claude-flow/`,
   `.claude/proven-config.json`, `.claude/.proven-config-version`, `.serena/`, `.playwright-mcp/`. Untracked files
   that are not ignored count as real. Ignored files count too unless they are regenerable: `git status --ignored
   --porcelain=v1` `!!` entries with a `bin`, `obj`, `node_modules`, `.vs`, `TestResults`, `packages`, `artifacts`, `dist`,
   `.serena`, `.claude-flow` or `.playwright-mcp` segment, or the two machine-written `.claude` files, are fine; any other
   (a `.env`) keeps the worktree, because `worktree remove --force` deletes ignored files. Added after the first dry run
   (12-06, 0 removed of 272, 156 kept only for it): Claude Code's `.claude/settings.local.json` and WPF's leftover
   `*_wpftmp.csproj` are fine too, and an empty untracked file (a redirect leftover such as `From`) is not a real change.
4. Its work is on the default branch. After one `git fetch --quiet origin` per repo per sweep, `git cherry
   origin/<default> HEAD` shows no `+` line (this covers rebase merges and a branch with no commits of its own), or
   `gh pr list --head <branch> --state merged` finds a pull request whose head commit contains the local HEAD (this
   covers squash merges). A merged pull request alone is not enough: a commit pushed after the merge would be lost
   (that happened once, see CLAUDE.md), so the local HEAD must be the PR's head commit or an ancestor of it, fetched
   from `refs/pull/<n>/head` if it is not local. With no `gh`, only the first check runs. The default branch comes from `refs/remotes/origin/HEAD`, falling back to `main`, then `master`.
5. Nothing runs from it that Deskbar may not end. A process whose executable is under the worktree, or whose command
   line names it, is a known helper or it is not:
   - Helpers are ended first (`Process.Kill(entireProcessTree: true)`): `testhost.exe`, `VBCSCompiler.exe`,
     `node.exe`, and `dotnet.exe` running MSBuild, vstest or testhost. Rules 1 and 2 already mean they are leftovers.
   - Anything else keeps the worktree, with the process named in the reason (for example a `Deskbar.exe` test build).
   Command lines are read with `ProcessTree.CommandLineOf`, the NtQuery path `SessionProcesses` uses, not WMI.

### Removing

`git worktree remove --force <path>`. `--force` is needed because bin, obj and the machine-written files are
untracked, and rule 3 has already ruled out real changes. Then `git branch -D <branch>`, which rule 4 makes safe and which is never run on the default branch (or `main` or
`master`), and
`git worktree prune`. The size is measured just before removal, off the UI thread. If the removal fails part way (a
locked file, a long path), the worktree is reported as kept with git's message, and `prune` tidies git's entry if the
folder is gone.

### What Petre sees

- Each owning task gets one line in its chat: "Removed its worktree `topic` and branch `topic` (3.1 GB)." Said on the
  UI thread through `ClaudeSessions.Say`. Only for a task closed within the last 7 days (its last move to Closed in
  `StatusLog`). Older ones are traced only, so the first sweeps after this ships do not post into dozens
  of old threads at once (my call).
- A worktree with no owner is removed with a trace line only.
- Kept worktrees that are not plainly in use, meaning older than 7 days with no open owner, are what "lists them for
  you" means. `task overview` (which the manager reads) gains one line when there are any: "N worktrees kept for you to
  judge (deskbar.cmd cleanup --dry-run, then cleanup report, lists them)". `cleanup report` after a dry run prints each with its repo, branch, age, size
  and reason.
- Nothing asks a question.
- Every sweep traces a summary: removed, kept by reason, time taken.

### After a removal

If the task comes back to life (a comment on a closed task resumes its session and reopens it), `ClaudeSessions.Resumable` checks the
session's joined folder, and `TranscriptOf` finds the transcript in any project folder. Usually that folder is the
repo root. When it is the removed worktree (a session started inside it), the sweep first rewrites the session's
recorded folder to the repo root, so Resumable stays true and a comment still resumes it rather than starting afresh
(my call, builder check). So the session resumes at the repo and makes a fresh worktree off main, which the worktree rule asks
for anyway. Still to measure while building: that `claude --bg --resume` from the repo root works when the transcript's
last `cwd` is gone.

## Where the code goes

- Core, pure and tested: `WorktreeSweep` takes facts per worktree (path, branch, owners and their status, last
  activity, real changes, merged evidence, processes) and returns Remove or Keep with a reason. `TranscriptFolders`
  pulls `cwd` values from transcript text. The overview line and the CLI report text live here too.
- Windows: `GitCli`, a thin runner over `ClaudeCli` with git found through `ToolLocator`, and the process scan.
- App: `WorktreeCleanup` gathers the facts, schedules the sweeps, removes, and says the lines. Wired from
  `ClaudeSessions.Stop` and the App start.
- Control: `cleanup [--dry-run]` and `worktree-cleanup on|off` in `ControlUsage`, with their `RemoteControl` cases.
- User docs: a short paragraph where the README describes tasks and worktrees.

## Left to the builder

- The exact helper list, if a build leaves another process kind behind.
- Whether `git cherry` needs the PR fallback in practice for this repo (rebase merges) or only for squash repos.
- Batching git calls so a sweep over 70 worktrees stays under a minute.
