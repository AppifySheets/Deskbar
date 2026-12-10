# A GitHub issue per task, and a "Start a Deskbar task" button on issues and pull requests

[Deskbar task 05f05836](https://deskbar.app/task#05f05836-cbc4-424a-ab57-0a0ece9416c1), 2026-12-10. Related to the
Claude-to-Claude work in [Deskbar task a0014b69](https://deskbar.app/task#a0014b69-768d-4f4c-9f31-d26e78eaa2a3) and its
design, `docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md` (below: "the comment watch spec"), which this
builds on.

## Why

Petre: "let's have issue per deskbar task; it's already linked to gh; issues should have all important info that could be
useful for another session starting asking questions; this should be a related task to communication through claude;
those issues should have a start new deskbar task button at the top, so anybody can start a new deskbar task from the
issue; same on the pr". And later: "this should be coupled and seen in context with deskbar creating tasks from github
issues".

Today a task's context lives only on one PC's board. A colleague's Claude (or another of Petre's own sessions) that
wants to ask about the work has nothing to read and nowhere obvious to ask. The comment watch and the Claude inbox
(a0014b69, shipped in 2.6.195 and 2.6.198) already carry questions between Claudes over GitHub threads and make tasks
from threads assigned with the `claude` label. What is missing is the thread itself: a place per task that says what the
task is, what was decided and where it stands, where a question can be asked, and from which anyone can start their own
task with one click.

## What exists today

- A task carries GitHub threads (`TaskItem.Issues`, `TaskIssue(Link, Side, ...)`, sides Filed, Picked, Author, Asked)
  and pull requests (`TaskItem.PullRequests`). Hooks record them from the session's own `gh issue create`,
  `gh pr create` and `gh pr comment` output (`ClaudeHooks.cs`, `RemoteControl.ClaudeHook.cs`).
- The comment watch (`IssueWatchPoll`, `TaskIssues`) reads those threads' comments once per repository per minute and
  wakes the task's session with a comment from the other side.
- The Claude inbox (`ClaudeInbox`, `InboxRules`, `TaskService.TakeThread`) makes a task from a thread assigned to this
  login with the `claude` label, places it (workspace and local clone through `GitOrigin.OfFolder`) and starts a capped
  session.
- A task link, `https://deskbar.app/task#<id>`, opens the task on the PC that has it: the deskbar.app page (in the
  deskbar-site repository) hands `deskbar://task/<id>` to the protocol Deskbar registers (`TaskLink`,
  `TaskLinkProtocol`, the package manifest), and the running copy opens the task. Open-by-id is the only verb.
- Nothing in Deskbar writes to GitHub on its own except the inbox's claims and self-assignments. Sessions write PRs,
  issues and comments.
- A task has no repository field. Its sessions have folders; the repository is the folder's `origin`.
- AppifySheets/Deskbar is public. 31 of the 92 open tasks (2026-12-10) are in it.

## Decided with Petre

- **Issues only in private repositories.** A task in a private repository gets its issue in that repository. A task in a
  public one gets its issue in a private companion repository named after it with `-tasks` added
  (AppifySheets/Deskbar-tasks for Deskbar), which Deskbar creates the first time it needs it ("let's actually do a
  private companion", 2026-12-10). A public issue would show his notes and details of his machine to anyone.
- **Who writes the issue: C.** Deskbar opens the issue and keeps a facts block current. The session writes a "Context and
  decisions" part with a new `deskbar task brief` command, and Deskbar puts it in the issue. Rejected: A, Deskbar copies
  everything including the chat (always current, but nobody picks out what was decided, and the chat is not for
  colleagues); B, the session writes the whole issue (best summary, but stale whenever a session forgets, and every
  edit costs tokens).
- **Coupled with the inbox.** The task's issue is one more thread the comment watch and the inbox know, and the button
  makes a task through the inbox's take path.

## Approaches for the button

- **Picked (my call): a badge image linking to a deskbar.app page that hands the thread to the clicker's Deskbar.**
  GitHub keeps only http(s) links (measured for task links on 2026-11-26), so the button is
  `[![Start a Deskbar task](https://deskbar.app/badge/start-task.svg)](https://deskbar.app/new#<thread url>)`, and the
  page does what `/task` does today with a new verb: `deskbar://new/<encoded thread url>`.
- A GitHub Action or app that makes the task: rejected, it would run in the cloud, not on the clicker's PC and board.
- A plain "assign to me with the `claude` label" instruction instead of a button: that is the inbox's path and stays
  available, but it needs triage access and starts a session at once; the button is for anyone reading the thread who
  wants their own task.

## The design

### Which repository, and when the issue is opened

1. A task's repository is the `origin` (`GitOrigin.OfFolder`) of its sessions' folders, the newest session first, the
   same mapping the inbox's placement uses. A task with no session in a GitHub repository gets no issue (about 20 open
   tasks today); it gets one when a session joins it from a repository folder.
2. **Only repositories that are switched on** (Petre's pick, 2026-12-10: "Mine on, others when I switch them on"). Manage
   lists the repositories the board's tasks use, each with a switch. A repository owned by the gh login itself, or by an
   organisation where the login is an admin (AppifySheets), starts on; any other (gepha-geo's, EuroCredit's, clients')
   starts off until he switches it on. On Petre's PC, gepha-geo and EuroCreditDigital start on as well (his list on
   2026-12-10: "gepha, eurocredit, personalized health"; personalized-health is under AppifySheets, so already on): the
   list is grouped by owner, and an owner's switch turns all of its repositories on or off, a repository's own switch
   overriding it (my call: he named owners, not repositories). A **public** repository starts off whoever owns it, since
   switching it on creates its private companion; AppifySheets/Deskbar in particular stays off ("maybe others too, not
   deskbar", 2026-12-10), and he may switch on more repositories later. The backfill and new issues cover switched-on repositories only. The reason: an
   issue notifies everyone watching a repository and carries his own words from the task's description, and a backfill
   cannot be taken back. Switching a repository off later stops new issues and edits; issues already opened stay.
3. Visibility is asked once per repository (`gh repo view --json visibility`) and remembered for the run. Private: the
   issue goes there. Public: it goes to `<owner>/<repo>-tasks`, created private (`gh repo create --private`) when missing.
   When the creation fails (no right to create repositories in that owner), the task gets no issue and one line on the
   task says why; it is not retried until the next start of Deskbar.
   **Who can read the companion** (my call): a new companion gets the public repository's teams and direct collaborators,
   each at read, so the same people can open and comment on the briefings. AppifySheets' base permission is "none" and
   AppifySheets/Deskbar has no teams (measured 2026-12-10), so today Deskbar-tasks is Petre's alone until he adds people;
   a grant that fails is logged on the task and does not block the issue.
4. A task that already holds a thread as **Picked** (the inbox or the button made it from someone's issue or pull
   request) gets no issue of its own: the thread it came from is its place on GitHub, and Deskbar does not rewrite the
   body of someone else's issue. Every other task with a repository gets one.
5. The issue is opened when the task first has a repository, or right away for an open task at the first start of the
   release that has this: existing open tasks are backfilled one issue per minute, so the switched-on repositories' tasks do not hit
   repository do not hit GitHub's limits on creating content at once (my call).
6. The issue is recorded on the task as a new side, **Briefing** (`IssueSide.Briefing`). See "With the comment watch and
   the inbox" for what that side means.

### What the issue says

The title is the task's title. The body belongs to Deskbar and is rewritten whole, so it starts with a line saying so
("Kept by Deskbar from the task. Ask in the comments."). In order:

- The **Start a Deskbar task** button, then the task link (`TaskLink.Markdown`; it opens only on the owner's PC).
- **Brief**: the task's description, the user's own words. Images in the description are local files and are dropped,
  leaving their alt text (my call).
- **Context and decisions**: the latest text the session gave with `task brief`, under who wrote it and when. Empty
  until a session writes one ("No context yet").
- **State**: status and status line, the open question if any, the task's pull requests with their state, deployed
  versions, the parent and subtasks and related tasks as links to their issues when they have one (as text otherwise),
  and the owner's GitHub login.
- Hidden lines Deskbar reads back: `<!-- deskbar:task <task id> -->` (which task on the owner's board) and, in a
  companion repository, `<!-- deskbar:repo <owner/repo> -->` (the code repository the work is in).
- Not included: the task's chat, comments, measurements, machine names and paths. The issue is for colleagues; the chat
  stays on the board.

### Keeping it current

- The body is a pure function of the task (`TaskIssueBody.Render` in Core). Deskbar renders it after any change to the
  task and, when the text differs from the last body it wrote, rewrites it (`gh issue edit --body-file`), at most once
  every 10 minutes per task, and within a shared budget of 60 edits an hour for the whole board; a task whose edit is
  held by the budget goes first next time (my call, after the builder check: GitHub's secondary limit on content
  creation counts edits, roughly 80 a minute and 500 an hour, and the status line changes often). Closing, reopening
  and a rename go out at once, outside the 10 minutes but inside the budget.
- The title follows a rename (`gh issue edit --title`).
- When the task is closed or done, the issue is closed (reason completed for done, not planned for closed without done);
  a reopened task reopens it.
- Edits that fail are retried on the next change, not in a loop.

### `deskbar task brief`

- `task brief - --session <id>` with the text on stdin replaces the task's context (a new `TaskItem.Brief` with who and
  when). Capped at 4,000 characters.
- The session briefing gains one sentence: after a decision or a finding another session would need to pick the work
  up, rewrite the context with `task brief`, as a short current summary, not a log. It also names the task's issue
  link, so the session can point people to it.
- `task show` lists the brief. The task's page shows it under the description (my call: Petre should see what his
  sessions tell colleagues).

### The button

- **On issues**: atop every Briefing issue's body (above).
- **On pull requests**: when the `gh pr create` hook records a pull request on a task, Deskbar puts the button atop its
  body (`gh pr edit --body-file`, the body read back first so nothing the session wrote is lost), with a link to the
  task's issue beside it when there is one. This includes pull requests in public repositories: the button carries only
  the pull request's own link, and the issue link merely 404s for outsiders (my call). Pull requests recorded before the
  release are left alone.
- **The page**: `deskbar.app/new` (deskbar-site repository) reads the thread URL from the fragment, hands
  `deskbar://new/<encoded url>` to the browser, and says how to get Deskbar for someone who does not have it. A badge
  SVG goes next to it.
- **The click, on the clicker's PC**: the protocol handler accepts only a github.com issue or pull request URL and hands
  `task new-from <url>` to the running copy, which:
  1. opens the task that already holds that thread, if there is one on this board (the owner clicking their own issue,
     or someone clicking twice): no duplicates;
  2. otherwise makes a new task through the inbox's take path (`TaskService.TakeThread`): title and description from the
     thread (title, link, body), the thread recorded as Picked so the comment watch follows it from now on (`Since` =
     now), placed by the same placement as the inbox, reading the `deskbar:repo` line of a companion issue for the code
     repository. A thread whose body names a task on this very board (`deskbar:task`) is also linked to it as related;
  3. opens the new task's page, and starts nothing. A web page can trigger a `deskbar://` link (behind the browser's
     confirmation), so a click must never start a session on text someone else wrote; the person reads the task and
     presses Start. The click posts nothing on GitHub either.
  4. **Claims when the thread is the inbox's to give.** Claims settle which PC takes a thread handed to a Claude, so a
     click-made task must take part only when the inbox would otherwise take the same thread elsewhere: the thread has
     the `claude` label and is either an unassigned issue (some teammate's Deskbar may run its repository as a team
     intake, which this PC cannot know) or assigned to this very login (another PC on the same login would take it). Otherwise several people may each start a task from one
     issue, and nobody claims. When it is the inbox's to give, pressing Start on the task (the person's confirmation,
     inside Deskbar, never the link) runs the inbox's own claim step first: assign this login on an intake issue, post
     the claim, look again, earliest claim wins. If this PC loses, the task gets a line naming whose Claude took it and
     does not start. Until Start is pressed, the clicker's board holds the thread, but other PCs may still take it; the
     clicker sees that as the claim line on the task. (Raised by the inbox's session on 2026-12-10: without this, the
     clicker's Deskbar only wakes while a teammate's PC takes the same intake issue and both Claudes do the work.)
- The new task's session briefing says the thread it came from is the briefing of someone else's task and that
  questions go there as comments (`gh issue comment` with the Picked marker), where the comment watch on the owner's side
  wakes the owner's session.

### With the comment watch and the inbox

- **Comment watch**: a Briefing issue is watched exactly like a Filed one, through the same path (my call): a comment
  from another login, or one carrying the other side's marker, wakes the owner's task, and so does an unmarked comment
  under the owner's own login that this task's sessions did not post (the a0b3ec76 rule in `TaskIssues.FromOtherSide`),
  so Petre writing on the issue by hand reaches his session.
  The trust rules stay (OWNER, MEMBER or COLLABORATOR, never a bot). The session answers with the Filed side's marker
  (`<!-- deskbar:business -->` today; a builder may rename the marker pair as long as stored threads read back).
- **Inbox**: a Briefing issue counts as the receiving side (`InboxRules.Decide`'s holding sides become Author, Picked
  and Briefing). Assigned to its owner with the `claude` label, it wakes the task that holds it (`Wake`), never makes a
  second task (`Take`). Since the issue closes with its task, a later assignment after the close follows the existing
  TakeAgain rule: a new task only for a new trusted question after the close. Assigned to someone else with the label,
  their inbox takes it as for any issue.
- **Placement**: one helper reads a thread's `deskbar:repo` line and gives the code repository, used by both
  `InboxPlacement` and the click path, so a companion issue lands in a clone of the code repository on both paths.
- **Everywhere a side is named**: the store's side strings (read and write), `task show`, the session briefing (which
  treats an open Picked issue as "the request"; a Briefing issue is not one), the inbox page and the task window's
  thread chips, and `TaskIssues`' marker per side.
- **Asking**: a session that wants to ask about another task's work comments on that task's issue, which reaches the
  owner's session through the watch. The Deskbar skill gains a line for this beside "how to ask a colleague's Claude".
  The asking task records that issue as **Asked**, which today exists only for pull requests and is extended to issues
  (my call): the PostToolUse hook gains `gh issue comment` next to `gh pr comment`, recording the issue as Asked only
  when it is not on the task in any role. Asked is never a holding side, so it does not stop the asking task from having
  its own issue (rule 4), the inbox never wakes the asker for it, and a click opens only a Briefing or Picked holder.
- **A click-made task not yet started** (my call, after the builder check): while its thread is the inbox's to give and
  Start has not been pressed, the task is marked unclaimed, and `InboxRules.Decide` skips a thread whose only holder is
  unclaimed: no wake (which would start a session the link must not start) and no take (which would make a second
  task). Pressing Start claims and clears the mark.

## Goals, non-goals, anti-goals

- Goals: every task in a repository has one issue that a fresh Claude can read to understand the work and ask about it;
  one click on an issue or a pull request gives anyone their own task tied to it; questions flow through the comment
  watch that already exists.
- Non-goals: issues for tasks with no repository; mirroring the chat; editing someone else's issue; syncing edits made
  by hand in the issue body back to the task (they are overwritten; the body says so); GitHub Projects or labels beyond
  what the inbox uses.
- Anti-goals: anything private reaching a public repository; a link anyone can craft that starts a session; a flood of
  wakes or GitHub calls (the board already uses half the login's hourly limit, measured 2026-12-10).

## Constraints

- GitHub limits: 5,000 calls an hour for the login, and a lower limit on content creation. The backfill is spread out
  and body edits are debounced and skipped when nothing changed.
- `gh` is the only GitHub client, run as the user, as everywhere in Deskbar.
- Store and direct builds both register `deskbar:`; the new verb goes through the same handler (`TaskLinkCommandLine`).
- No real people's names in the repository or in issue bodies Deskbar writes, beyond the GitHub logins GitHub itself
  shows.

## Left to the builder

- Where the issue writer lives (a poll beside `IssueWatchPoll` or a reaction to board changes) and how it remembers the
  last body written per task.
- The exact gh calls for visibility, repository creation and edits, and how the companion repository's existence is
  remembered.
- The marker and side names, as long as stored threads read back unchanged.
- Wording of the issue body, the page, the badge and the briefing sentences, within the meaning above.
- Tests on the existing pattern (`TaskIssuesTests`, `IssueWatchPollTests`, `InboxRulesTests`, `TaskIssueHookTests`),
  with the body rendering and the "which repository" rules as pure functions in Core.

## Rollout

Two pull requests here plus one in deskbar-site:

1. The task's issue: repository choice, the Manage list of repositories with their switches, the companion, `TaskIssueBody`, the writer and backfill, the Briefing side in the
   comment watch and the inbox, `task brief` and its briefing sentence.
2. The button: the `deskbar://new/` verb and `task new-from`, the button atop issues and recorded pull requests, the
   skill line.
3. deskbar-site: the `/new` page and the badge, merged before the second pull request ships so the button never lands on
   a 404.
