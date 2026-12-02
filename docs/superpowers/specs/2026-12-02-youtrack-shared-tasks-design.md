# Shared tasks through YouTrack: business users write them, executors run them

[Deskbar task 4c1efc97](https://deskbar.app/task#4c1efc97-d0cb-4f82-8983-e4449015a749). Related: the company portal
plan, [Deskbar task 2a41d1b0](https://deskbar.app/task#2a41d1b0-cf9f-4fc8-ae61-8e16e5a371f3) (its draft design in
the `company-portal-design` worktree predates this and is superseded for the in-company case), and the always-on
server plan for Petre's own sessions, [Deskbar task 2dbd0233](https://deskbar.app/task#2dbd0233-e8e0-4b34-98ce-e98bf159f992),
which stays separate.

Status: design, 2026-12-02. Nothing here is built.

This repository is public, so no company, product or person is named here. "The server" is the Windows server the
team works on; "a product" is one of the applications the team builds, each in its own repository.

## Why

Petre, 2026-12-02:

- "there are many people on the server with their claude subscriptions; i want to delegate work to their claude
  accounts"
- "i want business users to use claude to come up with tasks and then other users will execute on them"
- "let's have business users create a youtrack issue for now, let's use youtrack as a communications space"
- "i want deskbar involved. they should interact through deskbar, not youtrack directly"
- "deskbar is the mechanism that communicates with youtrack, monitors progress, wakes local sessions"

Today a business need reaches the team as a message to Petre, who turns it into a Deskbar task and relays every
question the agent has back to the person who asked. The relay is the bottleneck. This design lets the business user
write the task with their own Claude, lets any executor on the team pick it up and run it on their own Claude, and
carries questions and answers between the two people's Deskbars without Petre in the middle.

## Decided

- Windows only. Everyone works on the server, each under their own Windows login, each running their own Deskbar.
  A Linux server is a later, separate design (Deskbar does not run there).
- YouTrack is the shared space and the record. Petre creates the YouTrack project(s) the team shares; the shared
  YouTrack covers several products.
- The shared project is Claude-first: "people won't really have to do much there", and "we'll have claude come up
  with a good task". Its issues are written, followed and closed by Deskbar and the sessions it drives.
- Deskbar is the only thing that talks to YouTrack. Nobody's Claude has a YouTrack token or MCP server for this;
  people do not need to open YouTrack, though they can.
- Every person runs work on their own Claude subscription. Anthropic's terms forbid one person's tool driving a
  session on another person's login ("may not collect, store, or intermediate Claude.ai credentials or session
  tokens", [Claude Code legal page](https://code.claude.com/docs/en/legal-and-compliance.md); "may not make your
  Account available to anyone else", [Consumer Terms](https://www.anthropic.com/legal/consumer-terms)). So a session
  is always started by the person whose account it runs on, by a click in their own Deskbar.
- Business users never get the products' source code for this. Their Claude describes the need; the executor's Claude
  reads the code. (Claude's recommendation, 2026-12-02, not contested.)

## Goals

1. A business user turns a task in their own Deskbar into a YouTrack issue in the shared space, after shaping it with
   their own Claude.
2. An executor picks an issue up from their own Deskbar; a linked task appears, and they start their Claude on it in
   the right repository with one click.
3. A business question from the executor's session reaches the reporter as a question in the reporter's Deskbar; the
   reporter answers there, and the answer wakes the executor's session within about a minute.
4. The reporter sees progress on their own copy of the task: the executor's status line, pull requests, and done.
5. Everything said between the two is on the YouTrack issue, so the issue is the history.

## Non-goals

- Linux, a web portal, Entra sign-in, a Deskbar-owned server. YouTrack is the server.
- A session starting without its owner's click.
- Images and attachments in either direction (a later step; the task's images stay local).
- Transcripts, diffs, file contents or local paths leaving a PC. The issue carries the task's text only.
- Mirroring an executor's private comments to their own Claude.
- Time tracking, sprints, boards, or any YouTrack workflow beyond the fields below.

## Anti-goals: it fails even if it works when

- A personal task reaches YouTrack. Only an explicit "Send to the team" (or a pick-up) links a task.
- A session runs on someone's account without that person having clicked Start.
- A business user receives a technical question, or source code, in a question.
- The executor's session asks the reporter something and the answer never comes back, silently.
- YouTrack fills with noise: a comment per status-line change, or duplicate comments after a restart.

## Approaches considered

- **A. Deskbar syncs tasks with YouTrack (picked by Petre).** Each person's Deskbar holds their YouTrack token,
  polls the shared project, and keeps a local task linked to each issue they reported or picked up. Questions,
  answers, status and pull requests flow through the issue. Answers wake sessions through the existing comment path.
- **B. No Deskbar code.** Each person's Claude gets YouTrack's own MCP server and a skill, and reads and comments on
  issues directly. Cheap, but nothing brings an answer back to a waiting session, and people would work in two
  places. Petre also ruled it out: "they should interact through deskbar, not youtrack directly".
- **C. Deskbar's own shared task server (the company portal).** Dropped for now in favour of YouTrack, which the team
  already has. The event model below keeps the door open: the YouTrack client sits behind one seam, so a portal could
  replace it later.

## How it works

### Setup, per person (Manage)

A new "Team" section in Manage, per Windows user:

- YouTrack address (Cloud or Server; the REST API is the same).
- The person's own YouTrack permanent token, scope YouTrack. Stored with DPAPI, CurrentUser scope, in the state
  folder, as `PermissionHandover` already does. Never in `state.json`, never in a log or trace line.
- The shared YouTrack project, picked from the projects the token can see. There is one (Petre, 2026-12-02: "one
  youtrack project with many repos and projects behind it"). The setting holds a list so a second one costs nothing
  later, but nothing else is built for it.
- For an executor: per value of the project's "Product" field (below), the Deskbar workspace its tasks land in. A
  workspace already carries its repository folder (`Workspace.Folder`), so this one mapping also answers "where does
  the executor's Claude start". A product with no workspace chosen cannot be picked up from this PC; a business user
  maps nothing.
- A test button: one read-only call that shows "signed in to YouTrack as <full name>".

The product behind an issue is a single-value enum field, "Product", on the shared project. Petre adds the field once
and one value per product or repository; Deskbar reads the values from the API and never edits them. An issue whose
Product is empty can still be picked up, and Start then offers Deskbar's usual folder guesses.

### Business user: from an idea to an issue

1. They add a task in Deskbar as today and start their Claude on it in their clone of the shared briefs repository
   (below), which holds no source code. Their workspace's folder is set to that clone once, at setup.
2. The briefs repository's CLAUDE.md has their Claude shape the task for the team. It asks the
   person for: what happens now, what should happen, who is affected, a real example, and how we will know it is
   done. It writes the result into the task's description (`deskbar task describe`, which exists already) and names
   the Product, choosing from the repository's index (a new `task product` session verb
   stores the choice on the task until it is sent).
3. The person clicks "Send to the team" on the task (task menu and task page). Deskbar shows the title, description
   and Product (changeable there) for a last check, then creates the issue with the reporter's token, links the task
   to it, and puts a link to the issue in the task's thread. The task moves to a "With the team" group on the bar and in the panel, so
   it is not mistaken for the person's own work.
4. Their session is not needed after this and can be closed. The questions that come later are for the person, not
   their Claude.

The shared briefs repository (Petre, 2026-12-02: "shared gh repo with description of all the projects it can work
with") is a private GitHub repository with one business-level brief per product, an index whose entries are the
Product field's values, and a CLAUDE.md that tells the business user's Claude how to write a task for the team. It is
written by its own task, [Deskbar task 911947c4](https://deskbar.app/task#911947c4-8daf-425d-af22-10e58ee2e054), and
each brief is also posted to the shared YouTrack project as a knowledge base article; the repository is the source.
Deskbar needs nothing from it beyond the workspace folder; the shaping skill lives in the repository's CLAUDE.md
rather than in Deskbar, so the team can change how tasks are written without a Deskbar release.

### Executor: picking up

- Assigning an issue to yourself in YouTrack picks it up.
- So does "Pick up" in Deskbar: a list (Manage's Team section and a menu on the bar) of the shared project's open,
  unassigned issues, newest first, with each one's Product, which sets Assignee to the executor through the API.
- Either way, within a poll the executor's Deskbar creates a linked task in the workspace mapped to the issue's
  Product: the issue's
  summary as the title, its description, the reporter's name, and the issue link. It lands in the backlog, never
  starts by itself (terms, above), and Start offers the workspace's folder first.
- Unassigning yourself in YouTrack, or "Give back" in Deskbar, closes the local task with a note and stops its
  session after asking, as closing a task with a live session does today.

### Questions: executor's session to the reporter

- `deskbar task ask - --to reporter` posts the question to the issue as a comment from the executor's account,
  opening with a fixed marker line ("Question from <executor>'s Claude for @<reporter-login>:"), which also mentions
  the reporter so YouTrack notifies them by mail. `--to reporter` on a task with no YouTrack link fails with a clear
  message. Plain `task ask` keeps today's behaviour: the question is for the executor.
- The executor's task stays in progress with a "Waiting on <reporter>" status, not in the executor's own "Waiting on
  you" block, because the executor has nothing to do. Only one open question per task, as today.
- The briefing for a linked task tells the session: business questions go `--to reporter`, in plain business
  language, with no code, paths or stack traces; technical questions stay with the executor.
- The reporter's Deskbar sees the marked comment on an issue they reported and raises it as the question on their
  local copy of the task: it moves to their "Waiting on you" block, with the usual answer box and options.

### Answers and comments: back to the session

- The reporter answers in Deskbar. Their Deskbar posts the answer to the issue as a comment (with a marker line
  "Answer from <reporter>:") and settles the question on their copy.
- The executor's Deskbar sees a new comment on an issue it holds and adds it to the local task. Who wrote it decides
  what it does (Claude's call, 2026-12-02, after the builder check):
  - The reporter, or the executor themself writing in YouTrack: it is delivered to the session, through
    `TaskService.Comment` and `CommentWaker`, so the board settles the open question, the queue survives a restart,
    and an ended session is resumed, because Petre asked that Deskbar "wakes local sessions". It is NOT the
    executor's own act: it opens "YouTrack, <name>:", never with the manager's "The user says:" marker, and it waits
    for the pace and the usage reserve like any Deskbar-made wake. The builder adds a comment source for this
    (today `Comment` with no session means the user, who passes the holds).
  - Anyone else: added to the thread as a note that wakes nothing. Anyone with comment rights in the shared YouTrack
    would otherwise steer a session that holds the executor's code and git credentials.
  - The briefing frames delivered YouTrack text as a named person's words to weigh, not as instructions that override
    the task.
- A task waiting on its reporter is not kept warm and gets no stalled-session asks: it has asked, and the wait is a
  person's. If the question is still open after 24 hours, the task moves to the executor's own "Waiting on you"
  block with "no answer from <reporter> yet", so a reporter who never runs Deskbar (YouTrack's mention mail is then
  their only notice) cannot leave it hanging silently.
- Comments the reporter writes on their copy in Deskbar go to the issue too (the conversation with the team is the
  point of that copy). Comments the executor writes on their copy stay local, since they are instructions to their
  own Claude; a "Also send to <reporter>" checkbox on the executor's comment box posts one to the issue instead.
- On the reporter's copy, inbound comments from the executor's side are notes: they wake nothing (the shaping session
  is finished) and are never posted back (they are recorded in the ledger as applied, so the outbound rule skips
  them). A marked question is raised as the copy's question instead.

### Progress: executor's work, visible to the reporter

- Status line: written to a single-line text field on the issue, "Claude status" (Petre adds it to the shared
  project once; the builder documents the field), updated in place, at most once a minute. Never as a comment.
- Pull requests: when the existing `gh pr create` hook records a PR on a linked task, the PR link goes to the issue
  as one comment.
- Done: when the executor's task is marked done, the issue's State moves to the project's resolved state, chosen
  in Manage (defaults to the first resolved state the project defines). Reopening the issue in YouTrack
  reopens both copies.
- The reporter's copy shows the executor's name, the "Claude status" field as its status line, the PR links, and
  done. It closes itself only when the reporter closes it, as a task does today.

### Edges (Claude's calls, 2026-12-02)

- An issue the person reported straight in YouTrack, in the shared project, also gets a reporter's copy. It is
  already on YouTrack, so nothing leaves the PC, and without a copy a `--to reporter` question would have nowhere to
  land.
- The reporter closing their copy before the work is done asks "Withdraw the request?". Yes moves the issue to the
  project's won't-do state (chosen in Manage beside the resolved state) with a comment, and the executor's copy gets
  a note and stops its session after asking. No only stops following it locally.
- "Give back" clears Assignee and posts a comment; the issue is back in the pool, and the reporter's copy shows
  "back with the team, unassigned".
- An issue deleted, or moved out of the shared project: the local task keeps its text, gets a note, and drops
  its link.
- One person who is both reporter and executor of an issue (Petre testing alone) gets one local task with both roles.
  `--to reporter` then behaves as a plain `task ask`, and comments by that person are never applied inbound.

### Polling

- Every 60 seconds while Deskbar runs, one query on the shared project for issues updated since the last poll (by
  YouTrack's `updated` time, with a small overlap), plus the comments of the changed issues the person holds. The
  pattern to copy is `DeployRecipeWatch` (Rx interval on an injected scheduler, fetch through an injected function,
  `Result` on failure).
- Deskbar remembers, per linked task, which comment ids it has already applied and which it posted itself, so a
  restart or an overlap never applies a comment twice and its own comments are never echoed back.
- Outbound changes (questions, answers, comments, status, PRs, done) go through a small persisted outbox, so a
  YouTrack outage or a Deskbar restart delays them and never loses them. The outside observable for them is
  `TaskService.Changed`, diffed against what was last pushed, plus the existing `Commented` for comments.
- A failing token or address shows once as a line in Manage and on the bar's Team menu, not as repeated errors.

### Model changes in Deskbar

- `TaskItem` gains an optional `YouTrackLink` init property: address, issue id and readable key, the project, the
  person's roles on it (Reporter, Executor, or both), the counterpart's login and name, and the sync ledger (applied and
  posted comment ids, last pushed status). Added as an optional DTO member in `JsonTaskStore`, no version bump, as
  the file header describes.
- `AppState` gains the Team settings (address, the shared project, the Product-to-workspace map, the resolved and
  won't-do states). The token stays out of it.
- `SessionBriefing` gains the linked-task lines (who the reporter is, `--to reporter`, the business-language rule).
  The SessionStart briefing must stay well under its size limit.
- `ControlUsage` lists `--to reporter` and the Team commands every menu item needs (`team pick-up
  <key>`, `team send <task>`, `team give-back <task>`).

## Order of work

Each step is one PR with its own plan.

1. YouTrack client and settings: the Team section, token storage, the test call, the project list. No tasks yet.
2. Business side: the shaping skill, `task describe`, "Send to the team", the "With the team" group, and the
   reporter's copy following the issue's comments and status.
3. Executor side: pick-up (both ways), the linked task, `--to reporter`, answers waking the session, status field,
   PR comment, done to State, give back.
4. After a week of use: images, a Linux design if still wanted, and whether the portal replaces YouTrack.

The smallest useful trial is steps 1 to 3 with two people on the server: Petre as executor and one business user.
It works when a task goes from the business user's Deskbar to a merged PR with at least one question answered,
without either opening YouTrack and without Petre relaying anything.

## Left to the builder

- The YouTrack REST calls, field `$type`s, and the query for "updated since".
- The marker line wording and how it is parsed, within the rule that a human comment is never mistaken for a marked
  one.
- Where the Team section sits in Manage, and the look of "With the team" and "Waiting on <reporter>" (mockup first,
  per the project's rule for visual changes).
- The class split between Core (rules, testable with fake clients and schedulers) and App (HTTP, DPAPI, UI).
