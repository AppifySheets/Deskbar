# Keeping open pull requests on their base

This file holds the full text moved out of [CLAUDE.md](../../CLAUDE.md) on 2026-11-29 to make every session's start-up cheaper. CLAUDE.md keeps a short form of each rule and links here; this is the reasoning and history behind it.

- **While a pull request is open, rebase it only when GitHub cannot rebase and merge it itself,
  without being asked.** Once a session has opened a pull request, it watches it until it is
  merged or closed, and runs the `refresh-pr` skill when GitHub says it cannot land it: it
  conflicts (`mergeable` CONFLICTING), its commits cannot be replayed onto the base
  (`canBeRebased` false, not counted while the branch's first commit sits right on the base's
  head: a rebase there changes nothing, Deskbar-reports #150), or the repository requires it to be up to date and it is not
  (`mergeStateStatus` BEHIND). While GitHub is still computing (UNKNOWN), wait for its answer.
  Right before the rebase, and again right before the push, check that it is still open and
  still blocked, with the GraphQL query in the `refresh-pr` skill's step 2 (`gh pr view` has no
  `canBeRebased`, so a check through it reads MERGEABLE for a pull request GitHub cannot rebase).
  If it merged, closed or GitHub can now land it, leave it alone.

  This replaced "keep it on top of its base" on 2026-12-04 (Deskbar task cf33474c). The watch
  used to nudge on every move of main, and a session rebased and force-pushed
  [Deskbar #918](https://github.com/AppifySheets/Deskbar/pull/918) each time, once while Petre was
  merging it and once after it had merged. Petre: "you should only do rebases if the pr is still
  open", then "only do rebases if pr is still open AND it can't be rebase and merged from within
  gh". "Rebase and merge" rebases a pull request that is merely behind by itself: main has no
  "require up to date" rule, and GitHub reports such a pull request as MERGEABLE and CLEAN however
  far behind it is (measured on personalized-health #655, 22 commits behind). A rebase there costs
  a CI run and can race the merge. The price is that the commit that lands is not the one CI
  tested on the branch; the release build on main runs after the merge.

  **Deskbar does the watching when it can** (Deskbar task c8e6967d, spec
  `docs/superpowers/specs/2026-11-27-repo-watcher-design.md`): once a minute it asks GitHub about every
  pull request a task has in flight, and nudges the session when the checks on its head commit
  finish (task e741a4e0, once per head, from the same GraphQL request: no REST call), when GitHub
  cannot land the pull request, when it merges, and when the runs on its merge commit finish. A
  merge into another feature branch waits for the pull request that takes that branch on, and follows
  that one's runs (`RepoWatch.Stacked.cs`). A rebase nudge still waiting for
  delivery is dropped once the watch sees the pull request merged, closed or mergeable again.
  When the session's prompt line says Deskbar watches its pull request, do not run the loop
  below: rebase and push when the nudge comes, after checking the state as above.
  The Monitor below is the fallback, for a session whose prompt line does not say so (gh missing or
  signed out, Deskbar not running, a pull request no task owns). It polls every minute and stops by
  itself once the pull request is no longer open. The loop is
  [scripts/watch-pr.sh](../../scripts/watch-pr.sh); run it in a Monitor as
  `bash scripts/watch-pr.sh <pr number>` (a second argument names another `owner/repo`).

  **Mergeability comes before the pipeline** (Petre, 2026-11-25, while
  [Deskbar #517](https://github.com/AppifySheets/Deskbar/pull/517) kept conflicting: "if it can't
  be merged, it should act quickly to rebase and push"). A pull request GitHub cannot land outranks
  whatever the session is doing, a CI run it is watching included. Rebase, build Release with
  `-warnaserror` (the only local gate, since it is quick), and push with a lease at once. The full
  test suites are CI's job: a local run takes minutes, main moved again inside those minutes on
  [Deskbar #517](https://github.com/AppifySheets/Deskbar/pull/517), and the pull request sat
  conflicting between pushes. The local suites come back only when CI fails on the pushed head,
  to reproduce the failure. CI cancels the run on a head a newer push replaced, so pushing again
  mid-run costs nothing.

  A Monitor lasts at most 30 minutes and dies with the session, so re-arm it when it expires, and
  say in the final message that the watch ends when the session does. Pull requests here merge
  with "Rebase and merge"; squash would break the pull requests above in a stack. Branches are
  deleted on merge, so the next pull request in a stack retargets to main by itself. Since a
  pull request merely behind is no longer rebased first (2026-12-04), "Rebase and merge" may
  rewrite the bottom one's commits as it lands, and the one above then retargets to main still
  carrying the old copies. Measured 2026-12-16 on two stacks (#1414 under #1415, #1416 under
  #1419): once the bottom one landed, GitHub reported the one above as CONFLICTING with
  canBeRebased false, even though its own commits replay onto main cleanly. So a stack does not
  land by itself; the one above needs `git rebase --onto origin/main <old head of the one below>`
  and a push with a lease, then a fresh CI run. Record the lower branch's head before merging it,
  since the merge deletes the branch. A merge loop handed to the user should do this step itself
  (the one in [Deskbar task 55e23fe5](https://deskbar.app/task#55e23fe5-5e58-4eb7-a038-c3beda6c0b92) does);
  otherwise the watch says so and the session rebases it.
