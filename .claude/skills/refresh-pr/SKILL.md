---
name: refresh-pr
description: Rebase an open Deskbar pull request that GitHub cannot rebase and merge by itself onto its base, main or the pull request below it in a stack. Checks first that it is still open and really blocked, rebases, builds Release with warnings as errors, checks again and force-pushes with a lease, then leaves the tests to CI and watches the run until it is green. Use when GitHub says a pull request conflicts or cannot be rebased, when Deskbar's watch says it cannot land one, when asked to refresh or rebase a pull request, or when asked to stack several pull requests so they can be merged one after another. Not for a pull request that is merely behind its base: Rebase and merge rebases that one itself.
argument-hint: [optional-branch-name-or-pr-number]
allowed-tools: Bash(git *), Bash(gh *), Bash(dotnet *), Read, Grep, Glob, Edit
---

# Refresh a pull request

Pull requests here land with "Rebase and merge", which rebases a pull request that is merely
behind its base by itself. So a rebase is needed only when GitHub cannot do that: the pull request
conflicts, its commits cannot be replayed onto the base, or the repository requires it to be up to
date and it is not (Deskbar task cf33474c, Petre on 2026-12-04: "only do rebases if pr is still
open AND it can't be rebase and merged from within gh"). A rebase of a pull request GitHub could
land costs a CI run and can race the user's merge:
[Deskbar #918](https://github.com/AppifySheets/Deskbar/pull/918) was rebased while it was being
merged and once after. No version number is involved: the version comes from git history and a
pull request never edits it. CLAUDE.md's pull request rule says when to run this.

An explicit ask from the user to rebase or stack pull requests is the exception: do what was
asked, still stopping at step 1 if the pull request is no longer open.

Speed is the point. A pull request GitHub cannot land cannot be merged, and every
minute between the base moving and the push is a minute in which the base can move again. So the
only thing between the rebase and the push is a Release build (about 20 seconds cold). The test
suites run on CI; locally they took minutes on
[Deskbar #517](https://github.com/AppifySheets/Deskbar/pull/517), main moved again inside them,
and the pull request sat conflicting between pushes. Local tests come back only when CI fails.

## Input

A branch name or a pull request number: ``. If empty, use the branch checked out in the
current worktree.

To stack several pull requests, run the steps below once per pull request, bottom up: the first
on main, each next one on the branch of the one before it, with its base set to that branch
(`gh pr edit {number} --base {branch-below}`) so its diff shows only its own commits.

## Steps

### 1. Find the pull request and where to work on it

```bash
gh pr view {input} --json number,url,headRefName,headRefOid,baseRefName,state,mergeable,mergeStateStatus
git worktree list
```

- `MERGED` or `CLOSED`: stop and say so. There is nothing to refresh.
- `OPEN`: carry on.

Work in the worktree that has the branch checked out if it is yours. If another session's
worktree has it (it is often locked), look before touching anything:

```bash
git -C {their-worktree} status --short --branch
```

Uncommitted changes, or a branch ahead of origin, mean someone is working on it: stop and tell
the user. Clean and in step with origin means it is safe to rebase from your own worktree on a
local branch of a different name, since git will not check out a branch another worktree holds:

```bash
git fetch origin
git switch -c refresh-{number} origin/{headRefName}
```

Tell the user afterwards that the other worktree's copy of the branch is now behind origin.

### 2. Check whether GitHub can land it by itself

```bash
gh api graphql -F n={number} -f query='query($n: Int!) { repository(owner: "AppifySheets", name: "Deskbar") {
  pullRequest(number: $n) { state mergeable mergeStateStatus canBeRebased
    baseRef { target { oid } } commits(first: 1) { nodes { commit { parents(first: 2) { totalCount nodes { oid } } } } } } } }' --jq .data.repository.pullRequest
```

- `mergeable` UNKNOWN: GitHub is still computing. Ask again in a minute; do not rebase on a guess.
- `mergeable` CONFLICTING, or MERGEABLE with `canBeRebased` false unless the first commit's only
  parent is `baseRef`'s oid (then the branch already sits on the base's tip and a rebase changes
  nothing, Deskbar-reports #150), or `mergeStateStatus` BEHIND
  (only a repository that requires branches to be up to date reports it): GitHub cannot land it,
  so rebase.
- Anything else, behind its base or not: GitHub can land it. Nothing to do; skip to step 6 if a
  CI run is still going, otherwise report and stop.

### 3. Rebase onto the base

```bash
git rebase origin/{baseRefName}
```

Never merge the base into the branch: a merge commit stops "Rebase and merge" from keeping the
commits, and every pull request stacked above would have to be rebuilt.

A conflict: `git rebase --abort` and tell the user which files. Resolving code
conflicts is a decision about the change, not a refresh. One exception: a purely mechanical
commit, such as a rename, can be replayed by redoing the mechanical step on the new base, as long
as the result is checked by hand afterwards.

### 4. Build what will be pushed, and nothing more

The rebase brought in other people's changes, so the branch is now code nobody has compiled. A
build catches a conflict resolved wrongly and a warning the other change introduced, in seconds:

```bash
dotnet build Deskbar.sln -c Release -warnaserror
```

Do not run the test suites here. CI runs every one of them on the pushed head, and the push is
what makes the pull request mergeable again. A build failure is fixed on the branch before the
push; a pull request that does not compile is no better merged than conflicting.

A running Deskbar started from this worktree's `bin` locks the output; restart it from a copy
elsewhere first, never leave Petre without his bar.

### 5. Push to the same branch with a lease

Ask again first, as in step 2. The user may have merged or closed it while you rebased and built,
or GitHub may have come to say it can land it: then stop and leave the branch as it is on origin.

```bash
git push --force-with-lease={headRefName}:{headRefOid} origin HEAD:{headRefName}
```

The lease names the head read in step 1, so the push refuses if anyone pushed since. If it
refuses, fetch, look at what arrived, and tell the user rather than retrying. Never a plain
`--force`, never main.

### 6. Watch the CI run, and the base while it runs

```bash
gh run list --branch {headRefName} --workflow CI --limit 1 --json databaseId,headSha,status
gh run watch {id} --exit-status
```

Check the run's `headSha` is the head just pushed. Mergeability still outranks the run: if GitHub
says it cannot land the pull request while CI is going (the PR watch in CLAUDE.md says so), go
back to step 1 at once rather than waiting for the result. A base that merely moved is not that. Deskbar watches the pull request for
you and nudges you when that happens, as long as your prompt line says it does; the Monitor loop,
`bash scripts/watch-pr.sh <pr number>`, is the fallback, run only when the prompt line does not say so. CI cancels the run on the replaced
head by itself (the `concurrency` group in `.github/workflows/ci.yml`).

If the run fails, read the failing step (`gh run view {id} --log-failed`). Most failures say enough
there. Only when the log cannot explain one, run that test here, and only that test (Petre,
2026-12-10: "if any tests are running locally, they should move to ci"):

```bash
pwsh scripts/test-hidden.ps1 -Arguments 'Deskbar.sln -c Release --no-build --filter "FullyQualifiedName~<FailingTest>"'
```

The tests run on a hidden Win32 desktop, so none of their windows reach Petre's screen and his
Deskbar cannot tile them (it did, and it rearranged his windows for the length of every run). The
four `Category=Screen` tests need the visible desktop and are left to CI. Never run
`Deskbar.Windows.Tests` on his own desktop: `StaThread.Run` refuses while a Deskbar runs there.
Never run the whole suite here; CI runs it on the next push. Fix it on the branch, build, push, and
watch again.

### 7. Report

The pull request as a link, its base, its new head, and the CI run's result as a link, with any
local test run a CI failure called for. Do not merge it.
