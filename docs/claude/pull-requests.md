# Keeping open pull requests on their base

This file holds the full text moved out of [CLAUDE.md](../../CLAUDE.md) on 2026-11-29 to make every session's start-up cheaper. CLAUDE.md keeps a short form of each rule and links here; this is the reasoning and history behind it.

- **While a pull request is open, keep it on top of its base without being asked.** Other
  sessions merge all day, and each merge leaves every open pull request behind: GitHub can no
  longer fast-forward it, and what lands is no longer the commit that was tested. So once
  a session has opened a pull request, it watches the pull request's base (main, or the branch of
  the pull request below it in a stack) until the pull request is merged or closed, and runs the
  `refresh-pr` skill as soon as the base moves or GitHub says it conflicts.

  **Deskbar does the watching when it can** (Deskbar task c8e6967d, spec
  `docs/superpowers/specs/2026-11-27-repo-watcher-design.md`): once a minute it asks GitHub about every
  pull request a task has in flight, and nudges the session when the base moves, the pull request
  conflicts, it merges, or the runs on its merge commit finish. When the session's prompt line says
  Deskbar watches its pull request, do not run the loop below: rebase and push when the nudge comes.
  The Monitor below is the fallback, for a session whose prompt line does not say so (gh missing or
  signed out, Deskbar not running, a pull request no task owns). It polls every minute and stops by
  itself once the pull request is no longer open. The loop is
  [scripts/watch-pr.sh](../../scripts/watch-pr.sh); run it in a Monitor as
  `bash scripts/watch-pr.sh <pr number>` (a second argument names another `owner/repo`).

  **Mergeability comes before the pipeline** (Petre, 2026-11-25, while
  [Deskbar #517](https://github.com/AppifySheets/Deskbar/pull/517) kept conflicting: "if it can't
  be merged, it should act quickly to rebase and push"). A base move or a conflict outranks
  whatever the session is doing, a CI run it is watching included. Rebase, build Release with
  `-warnaserror` (the only local gate, since it is quick), and push with a lease at once. The full
  test suites are CI's job: a local run takes minutes, main moved again inside those minutes on
  [Deskbar #517](https://github.com/AppifySheets/Deskbar/pull/517), and the pull request sat
  conflicting between pushes. The local suites come back only when CI fails on the pushed head,
  to reproduce the failure. CI cancels the run on a head a newer push replaced, so pushing again
  mid-run costs nothing.

  A Monitor lasts at most 30 minutes and dies with the session, so re-arm it when it expires, and
  say in the final message that the watch ends when the session does. Pull requests here merge
  with "Rebase and merge", which keeps the commits of a pull request that is already on top of
  its base, so a stack merged from the bottom up lands without another rebase; squash would
  break the pull requests above. Branches are deleted on merge, so the next pull request in a
  stack retargets to main by itself.
