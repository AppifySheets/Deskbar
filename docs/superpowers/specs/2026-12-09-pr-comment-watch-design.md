# Sessions talk on pull requests: the issue watch follows PR comments

[Deskbar task a0014b69](https://deskbar.app/task#a0014b69-768d-4f4c-9f31-d26e78eaa2a3), 2026-12-09.

## Why

Petre wanted to ask a colleague's Claude session a question about the pull request it opened, and to get the answer
back in his own session without carrying it by hand. He asked for it to work like ecom-briefs: comments on the pull
request reach the other person's session, and the reply comes back to his. Everyone involved runs Deskbar (his answer,
2026-12-09), so both ends can be Deskbar's job.

Today the PR watch (`RepoWatch`) follows merge, conflicts and CI only. The issue watch (`IssueWatchPoll`,
`TaskIssues`, task 4c1efc97) already does the rest for issues: every minute it reads the comments of the issues on open
tasks, and a comment from the other side becomes a line on the task and wakes the task's session. To GitHub a pull
request's conversation is an issue thread (`repos/o/r/issues/N` and `.../issues/N/comments` answer for a PR number), so
the same watch can follow a pull request.

## Approaches

- **A, picked by Petre: reuse the issue watch.** A pull request becomes a second kind of watched thread in the issue
  watch, with the same memory, rules, thread lines and wake-up. Smallest change. Costs two gh calls per watched pull
  request per minute (about 1,200 an hour for ten, of GitHub's 5,000).
- B: read comments inside RepoWatch's GraphQL query. Nearly free in calls for a task's own pull requests, but pull
  requests a session only commented on are not in that query, so they would still need the issue watch: two sources
  feeding one set of rules.
- Rejected early: a loop in each session (what the issue watch replaced), and a GitHub Action answering mentions (a
  fresh cloud run without the session's context, which is the whole point).

## The flow

1. Petre's session runs `gh pr comment <pr> --body ...` on the colleague's pull request. The PostToolUse hook sees the
   command, takes the pull request's link from gh's output (it prints the new comment's URL,
   `.../pull/N#issuecomment-...`), and records the pull request on the session's task as **asked**. The session is told
   that Deskbar watches it for replies and that it should end its turn while it waits.
2. The colleague's task already has that pull request: their session opened it with `gh pr create`, so it is on their
   task as **own**. Own pull requests are watched for comments too.
3. Each minute Deskbar reads the thread. A comment from the other side becomes a line on the task ("On repo #N,
   login wrote: ...") and wakes the task's session with it, through the same quiet watch queue the issue watch uses.
4. The colleague's session answers with `gh pr comment`. If the question needs its person (a decision, something only
   they know), it asks them with `task ask` first and answers on the pull request once they reply.
5. Petre's session wakes with the answer.

It is symmetric: any session can ask on any pull request, and any session's own pull request hears questions.

## Rules

- **Which side a comment is on.** As for issues: a comment carrying the other side's marker is theirs; an unmarked one is
  theirs when another GitHub login wrote it. Different people need no marker. Two of one person's own sessions (one login)
  need it, so sessions start every comment they write on a watched pull request with a hidden marker line:
  `<!-- deskbar:author -->` on their own pull request, `<!-- deskbar:asker -->` on one they asked on. The issue markers
  (`deskbar:business`, `deskbar:executor`) stay as they are.
- **Who can wake a session.** Only comments whose `author_association` is OWNER, MEMBER or COLLABORATOR, and never a bot
  (`user.type` Bot, or a login ending in `[bot]`). Deskbar's own repository is public, so without this anyone could wake
  Petre's sessions with text of their choosing on any of his pull requests, and CI bots would wake them on every run. The
  same filter applies to issues, for the same reason. The wake message presents the comment as a colleague's message on
  the pull request, not as an instruction from the session's user.
- **Starting point.** An asked pull request counts comments created after the moment it was recorded (`Since`), as a
  picked-up issue does, so the reply cannot be swallowed by the first look. An own pull request starts the same way, at
  the moment it is recorded; pull requests recorded before this version are seeded at their first look, so comments
  already on them never flood a session.
- **Merge and close.** An own pull request gets no close or reopen line from this watch: RepoWatch already tells its
  session about the merge. An asked pull request gets one line when it is merged or closed (the issue JSON's
  `pull_request.merged_at` tells which), since that usually ends the conversation.
- **How long.** As for issues: while the task is open; closed or merged threads every fifth tick only. A task's deploy
  pull requests (`task pr --deploy`) are not watched for comments.
- **What else records a pull request as asked.** `task issue <pr url>` accepts a pull request link and records it as
  asked, for a comment posted some other way. The hook skips a pull request that is already the task's own.

## Where it shows

- The task's chip row: an asked pull request gets a pull request chip with the tooltip "Commented on from this task,
  watched for replies". An own pull request keeps its one chip; its tooltip gains ", watched for comments".
- The task JSON (`task show`) lists asked pull requests with the issues.
- The session briefing: the prompt line's watch hint names asked pull requests next to issues, with the marker to use. The
  `gh pr create` hint gains one sentence: Deskbar wakes the session with comments from others on it, and it answers with
  `gh pr comment`, its marker first.
- `ControlUsage` documents `task issue <url>` as taking an issue or a pull request.

## Non-goals

- Inline review comments on code lines and review verdicts (`gh pr review`). Conversation comments only; reviews can come
  later on the same path.
- Pull requests opened by hand rather than by a session's `gh pr create`: no task owns them, so nothing to wake.
- Questions a pull request's body puts to a person ("Petre, do we need them?"). That is GitHub's notification to the
  person, not a session's.
- Petre's own comments on his own sessions' pull requests: same login, unmarked, so they stay his own side, as today.
  He talks to his sessions on the task.

## Left to the builder

- How `IssueLink` learns its kind (a `Kind` field, or a sibling type), as long as the stored JSON of existing issues reads
  unchanged and a stored pull request link reads back (the store currently parses through the issues-only regex).
- Exact wording of the thread line, nudge and tooltip, within the meaning above.
- Tests on the existing pattern (`TaskIssuesTests`, `IssueWatchPollTests`, `TaskIssueStoreTests`, `TaskIssueHookTests`).

## Rollout

Each person's Deskbar must have the release with this before their sessions hear comments; until then a question simply
waits unanswered, which the asking session sees as silence. The colleague's release arrives through Deskbar's own update
check.
