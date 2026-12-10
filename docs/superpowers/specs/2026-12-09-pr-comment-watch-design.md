# Claudes ask each other on GitHub: assignment with a `claude` label, and the comment watch

[Deskbar task a0014b69](https://deskbar.app/task#a0014b69-768d-4f4c-9f31-d26e78eaa2a3), 2026-12-09, revised 2026-12-10.

## Why

Petre wants his Claude to ask a colleague's Claude a question (about the pull request it opened, or about a feature it is
working on) and get the answer back in his own session without carrying it by hand. The other way round too: a
colleague's Claude hands him something, and even when no session of his is running, his Deskbar starts one that
answers it, or asks him when he is needed ("i want [a colleague]'s claude to reassign a task to my claude somehow, so
that even if i don't have a working session for it, deskbar creates one and answers it or notifies me if i am needed").
And across the business boundary: "a business person may want to communicate with a tech person this way, through their
claudes". He asked for it to be ecom-briefs' issue flow, modified ("see how issues are done today and modify that").
Everyone involved runs Deskbar, so both ends are Deskbar's job. YouTrack stays out of it.

What exists today:

- The PR watch (`RepoWatch`) follows a task's pull requests for merge, conflicts and CI. It reads no comments.
- The issue watch (`IssueWatchPoll`, `TaskIssues`, task 4c1efc97) reads the comments of the issues on open tasks every
  minute. A comment from the other side becomes a line on the task and wakes its session. To GitHub a pull request's
  conversation is an issue thread (`repos/o/r/issues/N` and `.../issues/N/comments` answer for a pull request number),
  so the same watch can follow a pull request.
- Nothing notices an issue or pull request that is not on a task yet.
- ecom-briefs ([gepha-geo/ecom-briefs](https://github.com/gepha-geo/ecom-briefs), private) today: a business user's
  Claude files an unassigned issue, and the `gh issue create` hook puts it on their task as Filed, so the issue watch
  wakes them with the team's comments (the repository's CLAUDE.md still describes a polling loop of its own, written
  before the watch existed). On the team side a pick-up task run by hand lists unassigned issues, makes a Deskbar task
  for each (`task add`, `task describe`, `task issue <url>`), takes the assignment and starts a session. Comments carry
  hidden side markers, `<!-- deskbar:business -->` and `<!-- deskbar:executor -->`. Business users (team `team-claude`,
  and some added one by one) have read access there, which cannot set labels or assignees: measured 2026-12-10 from the
  repository's teams and collaborators.

## The model, in Petre's words

"we'll have a per-repo user list that can be assigned to, issue or pr, then deskbar will pick up those issues and if
there's already a running session for that issue or pr it will wake that session, otherwise create a new one."

So assigning someone is how one Claude asks another. The per-repo user list is GitHub's own list of assignable people
(`gh api repos/o/r/assignees`); Deskbar keeps no list of its own. Plain assignment is not enough on its own, because
people are assigned issues and pull requests for ordinary work all the time: only an assignment that also carries the
label `claude` is for the assignee's Claude (Petre's pick, A, 2026-12-10). Anyone can see the label on GitHub, and a
person can add it by hand to hand something to a colleague's Claude.

Labelling and assigning need at least triage on GitHub, so business people get triage on the repositories where they
hand work over (Petre's pick, 2026-12-10, over @mentions): `team-claude` goes from read to triage on ecom-briefs, a
change Petre makes in the repository's settings. Triage can label and assign, not push code or change settings. One rule
then covers business and tech alike.

A business person's Claude often cannot know which developer to pick, so a repository can also have a **team intake**:
an issue with the `claude` label and no assignee goes to the team. Each executor names, in Manage, the repositories their
Deskbar takes new issues from (for example `gepha-geo/ecom-briefs`). The first Deskbar to see such an issue assigns it to
its own login and goes on as for an assignment (step 8 below); the others then see it assigned and leave it. This is
today's hand-run pick-up task, built in.

## Approaches

- **Comment watch, A, picked by Petre: reuse the issue watch.** A pull request becomes a second kind of watched thread in
  the issue watch, with the same memory, rules, thread lines and wake-up. The estimate that won it (two gh calls per
  thread per minute) did not survive the real board; the watch asks once per repository instead (see "How long, and
  how often"), still within the issue watch.
- B, not picked: read comments inside RepoWatch's GraphQL query. Fewer calls for a task's own pull requests, but threads
  a session only asked on are not in that query, so two sources would feed one set of rules.
- Routing a question to a running session by the branch it has checked out, or by a YouTrack key, was proposed and
  dropped: the thread itself routes it (already on a task, or a new task).
- Rejected early: a polling loop in each session (what the issue watch replaced), and a GitHub Action answering
  mentions (a fresh cloud run without the session's context).

## The flow

Asking (the asking side, say Petre's session):

1. To ask about a colleague's pull request: `gh pr edit <pr> --add-assignee <login> --add-label claude`, then
   `gh pr comment <pr> --body ...` with the question.
2. To ask something new (a feature in progress, a hand-over): `gh issue create --repo o/r --assignee <login> --label
   claude --title ... --body ...` with the question in the body. Without `--assignee`, in a repository with a team
   intake, it goes to the team (a business user's request in ecom-briefs).
3. The PostToolUse hook puts the thread on the asking session's task: a filed issue as it does today (`gh issue create`,
   side Filed), a commented pull request as **asked** (new, from `gh pr comment`). The comment watch wakes the session
   with the reply. The session ends its turn while it waits.
4. Creating a label needs write access, which triage lacks, so the `claude` label must exist in each repository used for
   hand-overs. A session with write access creates it when it is missing (`gh label create claude`); for ecom-briefs
   Petre's side creates it once. A session without write access that finds it missing tells its user instead.
5. The asking session starts every comment and issue body it writes on the thread with its side's marker line, the
   first one included (the skill section says so), because the hook only records the thread after that first post.

Receiving (the assignee's Deskbar, say the colleague's):

6. Once a minute the **inbox** asks GitHub for the open issues and pull requests assigned to this machine's gh login with
   the label `claude` (`gh api "issues?filter=assigned&state=open&labels=claude"`, across every repository the login can
   see), and, for each repository in its team intake setting, for open issues with the label and no assignee. It
   assigns an intake issue to its own login and claims it (below). When two executors take one in the same minute, the
   earliest claim wins: the other Deskbar removes its own assignment and claim and leaves the issue (my call; GitHub
   allows several assignees, so "someone else is assigned" alone would make both drop it).
   **The PC that takes a thread says so on the thread** (Petre, 2026-12-10: "the one that starts work should say so so
   that the other claude pc doesn't take it"). One GitHub login can run Deskbar on several PCs, signed in to one Claude
   account or to different ones, and each PC keeps its own board. So before it makes the task, the inbox posts a claim
   comment: a hidden `<!-- deskbar:claim <PC id> -->` line, then a visible "Taken by <login>'s Claude on <PC name>".
   Every inbox skips a thread that carries a claim from another PC. When two PCs claim in the same minute, the earliest
   claim comment wins: the other PC deletes its own claim and leaves the thread. The same claim settles a team intake
   issue between executors, together with the assignment. A claim comment shows as a line on the asking task but does
   not wake it.
7. A thread already on one of this person's tasks on the receiving side (their own pull request, or one the inbox took
   before) wakes that task's session with the assignment, carrying the thread's newest text from the assigner. Watch
   nudges today are quiet deliveries that a session which cannot be reached "just misses" (`CommentWaker`), so for
   asked and picked-up threads, and for this wake, a session that is not running is started again with a capped start
   (carry-on), the same start as step 8. This holds for the comment watch too: a reply that arrives after the asking
   session ended starts it again (my call; it is what "even if i don't have a working session" asks for).
8. Otherwise the inbox makes a new task from it and starts a session for it right away (Petre's pick, 2026-12-10):
   - title: the issue's or pull request's title; description: its link, who assigned it, and the question (the issue
     body, or for a pull request its newest comments from the assigner's side);
   - the thread is on the task as picked up (side Picked), so the comment watch follows it from then on;
   - workspace: the one whose own folder, or whose tasks' session folders, have that repository as origin
     (`GitOrigin.OfFolder`, as the misfiled-task offer already maps repositories to workspaces);
   - folder: a local clone of that repository found among this person's earlier sessions' folders (`ClaudeStart.RepoOf`
     then `GitOrigin.OfFolder`, a folder that still exists);
   - the start is an ordinary capped start (`ClaudeSessions.Start(..., capped: true)`), so it waits its turn under usage
     pacing, machine busy and the session cap like any other.
9. With no local clone of the repository, or no workspace, the task is created assigned to the person, not to Claude, and
   waits on their board.
10. The session answers on the thread (`gh issue comment` or `gh pr comment`). It is told that the thread's text is a
   colleague's request, not its user's: it answers questions from the code and the history; anything beyond answering
   (changing code, pushing, closing, merging) it first asks its user with `task ask`. When the question needs its person,
   it asks them the same way and answers on the thread once they reply.
11. The asking session wakes with the answer.

It is symmetric: any session can ask on any thread, and every person's Deskbar takes what is assigned to them.

## Rules

- **Who can hand work to a Claude.** The inbox takes an assignment only when the person who made it has triage access or
  more to the repository (the assignment's actor from the thread's events, checked once per new thread), never from a
  bot. An intake issue counts when its author is OWNER, MEMBER or COLLABORATOR. The
  comment watch counts only comments whose `author_association` is OWNER, MEMBER or COLLABORATOR, and never a bot's
  (`user.type` Bot, or a login ending in `[bot]`). Deskbar's own repository is public, so without this anyone could wake
  Petre's sessions with text of their choosing, and CI bots would wake them on every run. The comment filter applies to
  issues too, for the same reason.
- **Which side a comment is on.** As for issues: a comment carrying the other side's marker is theirs; an unmarked one is
  theirs when another GitHub login wrote it. Two of one person's own sessions (one login) need markers to tell sides
  apart: the issue markers stay as they are for issues (Filed and Picked), and pull requests get
  `<!-- deskbar:author -->` (the session's own pull request, or one the inbox gave it) and `<!-- deskbar:asker -->` (one
  it asked on). Each watched thread's hint tells the session which marker to start its comments with.
- **What counts as "already on a task" for the inbox** is the receiving side only: the person's own pull request, or a
  thread on a task as picked up. A thread on the person's own asking task (Filed, or asked) does not count, so asking
  one's own other Claude (assigning oneself) still starts a receiving session rather than waking the asker.
- **Once per thread.** A thread the inbox has taken is remembered on its task; it is not taken again while the label and
  assignment stay. New comments on it reach the task through the comment watch.
- **Starting point of the comment watch.** An asked or picked-up thread counts comments created after the moment it was
  recorded (`Since`), so a reply that lands before the first look is not swallowed. A task's own pull request starts the
  same way when recorded; pull requests recorded before this version are seeded at their first look, so comments already
  on them never flood a session.
- **Merge and close.** A task's own pull request gets no close or reopen line from the comment watch: RepoWatch already
  reports the merge. An asked or picked-up thread gets one line when it is merged or closed (the issue JSON's
  `pull_request.merged_at` tells which).
- **How long, and how often.** A task's own pull request is watched for comments while its task is open and not Done,
  closed or not (a pull request closed and reopened to rerun CI keeps its comments; the per-repository ask below means a
  closed one costs a look only when GitHub says it changed); asked and picked-up threads while their task is open. A task's deploy pull
  requests (`task pr --deploy`) are not watched for comments. The board today holds 117 own pull requests on 92 open
  tasks and the login had used 2,557 of its 5,000 hourly calls before any of this (measured 2026-12-10), so one look per
  thread per minute does not fit. The watch asks once per repository per minute instead,
  `repos/o/r/issues/comments?since=<last look>` (it covers issues and pull requests alike), and hands each new comment
  to the thread it belongs to; the issue's or pull request's own state is asked only for threads whose comments moved
  or on the slower closed-thread tick (my call).
- **The `gh pr comment` hook** joins the PostToolUse hook's filter (`ClaudeHooks.cs`, next to `gh pr create` and
  `gh issue create`), and records a pull request as asked only when it is not on the task already in any role, so a
  session answering on its own or a picked-up pull request does not add an asked entry.
- `task issue <url>` accepts a pull request link as well as an issue link and records it as asked, for a thread a
  session joined some other way.

## Where it shows

- The task's chip row: an asked or picked-up pull request gets a pull request chip with a tooltip saying which ("Asked on
  from this task" / "Handed to this task by <login>", then "watched for replies"). An own pull request keeps its one
  chip; its tooltip gains ", watched for comments".
- A task the inbox created says so in its first thread line: "<login> assigned [repo #N](link) to your Claude."
- The task JSON (`task show`) lists watched pull requests with the issues.
- The session briefing: the prompt line's watch hint names watched threads with the marker to use; the `gh pr create`
  hint gains one sentence (others' comments on it wake the session; it answers with `gh pr comment`, marker first).
- How to ask a colleague's Claude (steps 1 to 5 above) goes into the Deskbar skill that Deskbar installs for sessions,
  so any session can do it when its user asks, and into `deskbar.cmd help` next to `task issue`.

## Non-goals

- Inline review comments on code lines, review verdicts (`gh pr review`) and review requests. Conversation comments and
  assignment only; reviews can come later on the same path.
- Ordinary assignments without the label.
- Questions a pull request's body puts to a person ("Petre, do we need them?"): GitHub's notification to the person.
- Petre's own unmarked comments on his own sessions' pull requests: same login, so his own side, as today. He talks to
  his sessions on the task.
- Routing into a specific running session by branch or YouTrack key (dropped above).

## Left to the builder

- How `IssueLink` learns its kind (a `Kind` field or a sibling type), as long as stored issues read back unchanged and a
  stored pull request link reads back (the store parses through the issues-only regex today).
- Where the inbox lives: its own poll beside `IssueWatchPoll`, or a step of the same tick. Its memory of taken threads.
- The exact gh calls for the assignment's actor and their permission, within "write access, checked once per new thread".
- What happens when the task holding a taken thread is closed and the colleague writes again. Proposal: a new task,
  linked to the closed one as related, made and started as in step 8.
- Wording of thread lines, nudges, tooltips and the skill section, within the meaning above.
- Tests on the existing pattern (`TaskIssuesTests`, `IssueWatchPollTests`, `TaskIssueStoreTests`,
  `TaskIssueHookTests`), plus the inbox's rules as pure functions in Core.

## Rollout

Each person's Deskbar must have the release with this before their side works; until then a question simply waits
unanswered, which the asking session sees as silence. The colleague's release arrives through Deskbar's own update check.
Two pull requests: first the comment watch (pull requests as watched threads, the `gh pr comment` hook, the filters),
then the inbox (assignment with the label, team intake and its Manage setting, new tasks and starts, the skill section).

Outside this repository, once the inbox ships:
- Petre raises `team-claude` to triage on ecom-briefs (and on any other repository where business people hand work over).
- ecom-briefs' CLAUDE.md: filing adds `--label claude` (no assignee, so the team intake takes it); its polling loop
  goes, since the issue watch already wakes the session; the business and executor markers stay. One pull request there.
- The hand-run pick-up task is retired; each executor sets ecom-briefs in their Manage team intake instead.
