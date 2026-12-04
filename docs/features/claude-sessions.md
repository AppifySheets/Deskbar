---
title: Claude Code sessions
summary: Run many Claude Code sessions side by side, a workspace each, and see on the bar which one has finished or is waiting for you.
order: 1
clip: claude-many
---

Give each Claude Code session a workspace of its own, and the bar shows every one of them at once: which session has finished, which one is waiting for a permission, and one chord or one click to get there.

## How to use it

Supervising coding agents is not one task in one editor. Each agent you run wants its own editor window, its own terminal and its own browser tabs, often its own running copy of the thing under test. A workspace is a real Windows virtual desktop, so one per session keeps each cluster of windows together and off the taskbar of the others. Related sessions can share a group, for example two agents working on one project.

When a session finishes a reply, or waits for a permission, while you are on another workspace, that workspace's name and colour rail flash orange on the bar and the session's VS Code icon glows. The row stops once you go there. The window's border then blinks orange for five seconds so you can see which one asked, and the glow ends with it, or as soon as you click or type in that window. A window whose taskbar button flashed, a chat message for example, blinks the same way.

Deskbar finds the session's window by its folder. When several VS Code windows show the same folder, say one repo open in a few worktree sessions, it picks the one whose title starts with the session's name, which is there while the session's Claude tab is the active tab in its window. If no title says, the row still blinks but no icon glows, rather than lighting the wrong one.

To go there, click the workspace's row on the bar, or hold `Win+Ctrl` and tap `Tab`. The chord walks your workspaces in most-recently-used order, so when you are alternating between two sessions, one tap takes you back to the other. You land in the window you were last using in that workspace, so you arrive typing.

Quick find (`Win+Alt+Space`) searches every VS Code editor tab on every workspace, and an open Claude Code session is one of them, because each session is a tab named after the session. Type a few letters of its name and press Enter.

Links and windows a session opens land in that session's workspace, not on the one you are looking at. Deskbar's skill tells every Claude Code session on the machine to open links with `open`, start programs with `start` and move the windows it opens with `move --no-follow`. Apart from the skill, a window opened by another app joins that app's workspace, so a link you click in the session's editor opens its browser window beside the editor. A background session has no editor or terminal window of its own, so a program it starts, such as the browser a browser-automation tool opens or an app it builds and runs, goes to the workspace of the session's task instead.

Seven VS Code windows all named `VSC` tell you nothing. **Name *app* windows by folder** on a VS Code icon's menu names each window after the folder, project or session it holds instead, and follows the window when it opens something else.

## Each session keeps a task

Every Claude Code session works on a task in the bar's [task list](tasks.md), so the list shows what each one is doing without you switching to it.

- When a session starts, Deskbar tells it the open tasks on its workspace that are Claude's to take (a note you assigned to Claude in the [tasks window](tasks.md#the-tasks-window), or a task a session had before) and Claude tasks on no workspace. Once it knows what it is working on, it joins the task its work continues or creates one. A session in a folder no VS Code window shows, say one running in a terminal window, is offered that workspace's tasks and makes its task there: the workspace of the latest task worked on in the same repo (a worktree counts as its repo). Only when the board has never seen that repo does it get the Claude tasks on no workspace alone, and make its task on none. Your own notes on no workspace are never offered to a session, and neither is a note on its workspace that you left assigned to yourself.
- A session that has neither joined nor made a task two minutes after Deskbar first sees it in Claude Code's list gets a task made for it, named after the session. Every running background session (`claude --bg`) gets one this way, whoever started it: you in a terminal, a script, another session or the manager, and also one that started while Deskbar was closed or before Deskbar restarted for an update. A session in a terminal or a VS Code panel gets one only after it has said something to this Deskbar (its start, or a prompt), so a scripted `claude -p` run never does. A probe running in the temp folder or in a background job's scratch folder never gets one, and neither does a finished background session that Claude Code still lists but no longer runs.
- A session that joins one of your notes makes it Claude's work: the line turns orange, and the session can mark it done.
- The session keeps a short status line under the task's title, such as "waiting for CI on #398".
- Before a session starts on a task, it looks through the open and closed tasks for the same or related work. It links what it finds with `task relate`, reads the linked tasks' sessions' conversations (the `task join` reply lists them as `linked`), and when its task turns out to be work already done or under way elsewhere it closes it as a [duplicate](tasks.md#duplicates-and-related-tasks) with `task duplicate-of` rather than redoing it. That is the one close a session makes; reopen the task if it got it wrong.
- A session that joins a [subtask](tasks.md#subtasks) is told about its family: the parent, with your description and its last comments, the other subtasks, and every Claude session on them with its folder and the file its conversation is kept in. It reads the end of the parent session's conversation before it starts, so a subtask's title can be the whole brief. A session on a parent is told about its subtasks, a resumed session hears it again, and `task family` prints it on demand. A session can split its own work with `task subtask`: the new subtask is Claude's, and a background session starts on it at once in the splitting session's repo, with no window of its own (it shows in the tasks panel, where Open Claude attaches to it; `--model <name>` picks its model). With `--no-start`, which a session adds only when you asked for the piece to wait, it stays in the backlog and the next session on the workspace is offered it, and **Start Claude on this** on a subtask with no session of its own offers the parent's repo first.
- A task you wrote a description for (Edit in the [tasks window](tasks.md#the-tasks-window)) shows the first part of it in the briefing, so a note you hand to Claude can carry its brief. The description is yours: a session never writes it, and its own status line is the only line it keeps.
- When it needs a decision from you, it asks through its task. The task moves to the top as "Waiting on you" with the question, and the workspace blinks. The session itself says when the question is settled, with `task answered`: it runs that once your reply settles the question, or once it settles it itself, and the task goes back to in progress, the blink stops and the task leaves the bar's list. Your message alone does not do it, so a `/loop` or scheduled check-in cannot answer for you; while the question is open, each prompt reminds the session of it. The bar lists only the tasks assigned to you, and a session's task is yours exactly while it is waiting on you or done (`task ask` and `task done` hand it to you, `task answered` and your next message after it was done hand it back to Claude). It stays in the tasks window, and comes back to the top of the bar when the session asks again. Switching to the session's window or its workspace does not take it off.
- The question is in the task's thread too, as the session's message, in orange while it waits on you, so your reply sits right under what it answers. Open the task's line in the tasks panel and the question leaves the line, since the thread under it shows it; fold the line and the question is back under the title. The task's own window works the same way: its thread holds the question, and the box at the top keeps only the rest. A question asked again word for word is not repeated in the thread, and once it is settled it folds away with the session's other comments. Questions asked before this change are not in their threads and stay on their lines.
- A question can offer answers. A session that expects a short answer ("Merge it", "Not yet") ends its question text with a line `--options` and then up to 4 answers, one per line, each at most 40 characters and all different. Deskbar keeps them with the question, so the Inbox page shows them as buttons under the question; one click answers with the answer's exact words as your comment, as typing it would (see [The Inbox](tasks.md#the-inbox)). They are on stdin like the rest of the text, never a `--option` word on the command line. A list that breaks a limit refuses the whole ask and nothing is stored. The start briefing tells every session about them, and a session that asks without options is reminded in a `hint` field of the reply to `task ask`. A session that forgets them but lists its choices as lines starting "A: ...", "B (my pick): ..." still gets buttons, one per letter (A, B, up to D, with no letter skipped); a deploy hand-over never does. The answers go whenever the question does: when it is answered, replaced by a new ask, set aside by your reply, or the task is done or closed.
- A question that asks you to merge a pull request settles itself when the pull request is merged. When a waiting task's question links a GitHub pull request, Deskbar asks GitHub every 30 seconds, through the `gh` program, where it stands. Once it is merged or closed (every one, when the question links several), the task goes back to in progress and leaves the bar's list straight away, without waiting for the session to run `task answered`, and a line from Deskbar in the thread says so: "Question settled: [Deskbar #504](https://github.com/AppifySheets/Deskbar/pull/504) was merged." A question that only mentions a pull request that was already merged before it was asked is left for you. Without `gh`, or with `gh` signed out or offline, nothing changes and the session settles the question as before.
- A question you have replied to stops waiting on you once Claude works on it again. When you answer a waiting task, with a comment on it or a message in its session's terminal, and its session then gets to work, the task leaves "Waiting on you" and shows under "Claude working" within about half a minute, and a line from Deskbar in the thread keeps the question: "Set aside while Claude works on your reply:", with the question quoted under it. That line folds away once the question is back, answered or settled. At the end of that turn the session is asked whether the question still holds: if it does, it asks again and the task is back in "Waiting on you" where it was; if your reply settled it, the session runs `task answered`. If the session stops without doing either, the task comes back to you with the question as it stood. A session that is busy only because it just asked, or because it is rebasing its pull request while you have not replied, keeps the task waiting, and so does a task you snoozed.
- Settling a question with `task answered` also settles the comments the session wrote since it asked: they stay, folded away in the List's thread behind a "N settled comments" line, and dimmed in their places on the task's Inbox page. A session can settle one of its own comments with `task comment-settle <comment-id>`.
- Sessions are taught to keep a task lean: say what needs you, and nothing else. The title is a few words, the status line one short phrase, and a comment is rare, for a result you must know (a decision made for you, a blocker) in a line or two, with no progress logs or findings dumps. When the next move is yours, a pull request to merge among them, the session asks through the task, so it waits on you at the top of the list with what you must do. It marks the task done only when nothing waits on you; once you have merged its pull request, it settles the question and marks the task done. Only you close a task. A message to a session whose task is done takes it back to in progress. If you close a session's task, its next prompt tells it so: the session reopens the task if your message carries on with that work, and makes a new task for anything else. Resuming a session whose task you closed reopens the task.
- On the bar a Claude task is counted in the kind buttons above your notes ("9 questions", "15 to merge"), not drawn as a line, so the bar's lines are your own notes. With **Claude lines on the bar** ticked in the Inbox's Filter sheet it is a line again, told from your notes by its orange edge alone: it has no VS Code icon, and its title starts at the line's left edge, as a note's does.
- A resumed session keeps its task as it was; a session that ends leaves its task open, with "no live session".
- Sessions run without anyone at them, such as `claude -p`, Agent SDK runs and scheduled agents, are told nothing and make no tasks.

A finished reply still only blinks the workspace; it does not change the task.

A session stopped on one of Claude Code's own dialogs does change it. If a dialog has waited about six seconds without you touching it, the session's task asks you: it moves to "Waiting on you" with a question saying what the dialog wants, and it goes back to in progress within about five seconds of you answering in the session, Esc included. The questions read like this:

- a permission prompt: "Allow Bash in the session: git push origin main", with the tool and the command, file or address it is about;
- a plan to approve: "Approve the plan in the session: " and the plan's first line, or "Approve Claude's plan: " when the plan's card was on the task's page as the question was asked (see below);
- an MCP server asking for input: "Answer github in the session: " and the server's request;
- anything else Claude Code stops on, such as "Session paused" (a fallback model or usage credits to choose), a sandboxed command asking for network access, or a teammate's permission question: "Answer in the session: " and Claude Code's own words;
- Claude's multiple-choice questions, as before: "Answer in the session's terminal: " and the question with its choices.

A prompt you answer straight away never reaches the task. A task already waiting on you keeps its question, a done task stays done, and while the permission card below shows a prompt, the card is the question. The idle "Claude is waiting for your input" notice does not ask: the turn ended, and the session asks through the task itself when it needs you.

A session can also add a note for later to its own workspace (the one its VS Code window is on, else its own task's, else its repo's latest task's), and a script can add one with `task add`.

## Going to a session, and starting one

Double-click a task's line, on the bar or in the tasks window, and you go to its workspace and then to its session:

- A background session (one started with `claude --bg`, by Deskbar or by you) gets a Windows Terminal window attached to it with `claude attach`, titled after the task with "· Claude" on the end and in Deskbar's own terminal look. On the bar and in quick find it carries Claude's icon, taken from your `claude.exe`, rather than the terminal's, so a session's window stands out from your other terminals. If that window is already open, it comes to the front instead: only one window can be attached to a session at a time, and a second one would take the session from the first.
- A session you started in a terminal or a console window brings that window to the front. A session you started in VS Code brings its VS Code window to the front.
- A session that has ended is resumed first, then its window opens.
- When there is nothing to bring forward (no window holds the session, or the session has ended and Claude Code no longer keeps it), the task's chat says so in one line.
- A note with no session just takes you to its workspace. A double-click never starts a session.

The first click of that double-click opens the task in the tasks panel. To go to the session without that, right-click a Claude task's line and pick **Open Claude**, right after Edit, on the bar and in the tasks window: it does what the double-click does, and the task stays as it was. In the tasks panel a Claude task's line also has an **Open Claude** button, the small open-in-window icon next to its comments, that does the same in one click.

Closing the terminal window only detaches it. The session keeps running, and the next double-click opens a new window on it.

Switching to a session's terminal window works the other way round too: its task becomes the selected one, highlighted on the bar and in the tasks panel as if you had clicked it, so you can see which task the terminal in front belongs to. If its line is scrolled out of sight, on the bar or in the open tasks panel, the list scrolls just far enough to show it. It stays selected when you move on to another window. A VS Code window does not select anything, since one folder can hold the sessions of many tasks.

The window uses a Windows Terminal profile of Deskbar's own, "Deskbar Claude": VS Code's Dark Modern colours, JetBrains Mono (Cascadia Mono where that is not installed), Claude's orange bar cursor and no scrollbar. Deskbar installs it while **Claude Code sessions keep their tasks in the task list** is ticked and removes it when you untick that box or **Teach Claude Code about Deskbar** above it.

This needs the Claude Code CLI on the PATH (the native install puts `claude.exe` in `%USERPROFILE%\.local\bin`) and Windows Terminal. Without them the items are hidden or say why they cannot work: a start or a window that fails tells you in a message box as well as in the task's thread. When Claude Code is not installed at all, "Start Claude on this" asks whether to install it. Yes opens a terminal in the folder you chose that runs Claude Code's official installer and then starts the task's Claude session there, so you can sign in and trust the folder, after which it starts on the task. No leaves the reason, with the manual install line, in the task's thread. Claude is not started on a closed task.

Deskbar's sessions also use Git (for their own work, and because Claude Code on Windows runs its shell through Git's bash) and GitHub CLI (for pull requests, and for Deskbar's watch on them). The install window above installs whichever of the three is missing, in one go. When Claude Code is there but Git or GitHub CLI is not, the first "Start Claude on this" (or add box start) after Deskbar starts asks whether to install them. Yes opens a terminal in the chosen folder that installs them, asks you to sign in to GitHub when it installed GitHub CLI, and then runs the task's Claude session there. No starts the session as usual, and Deskbar does not ask again until it restarts. A start nobody clicked never asks. Everything installs for your Windows account only, with no administrator rights: Git for Windows' official installer into `%LOCALAPPDATA%\Programs\Git`, GitHub CLI's official zip into `%LOCALAPPDATA%\Programs\GitHub CLI`, each added to your user PATH, and Claude Code with its own installer into `%USERPROFILE%\.local\bin`. Nothing installs on its own when Deskbar starts.

Manage's Settings tab lists the three under **Claude Code sessions keep their tasks in the task list**, each found or missing, with an **Install what is missing** button that opens the same terminal in your home folder.

To hand a task to Claude, pick **Start Claude on this** on its menu (right after Edit, on the bar and in the tasks window) or the button of that name in its thread. The menu has the item only on a task no session has worked on. A task Claude already has shows **Open Claude** there instead, which resumes an ended session. Its thread has the button only while none of its sessions is running: a running session is listed there with **Open**, and once every session has ended the button starts a fresh one. Deskbar starts a background session with the task as its first message, so it gets to work at once, and joins it to the task. No terminal opens. After a few seconds the task's line shows Claude working, and **Open Claude** opens a window on the session when you want to watch it. The folder is the repo of the task's latest session. A task without sessions starts in the workspace's own folder, when it has one (below). Without one it is offered the repos its workspace knows, from its other tasks' sessions and its VS Code windows: with one, it starts there; with several or none, a short list at the pointer ends with "Choose a folder…". Right-click a folder in that list for **Always start here**, which makes it the workspace's folder and starts there, or **Don't offer this**, which takes a wrong guess off the list for good. A second session beside a running one is rarely what you meant, so nothing in the window offers it; `deskbar task start` still starts one.

### A workspace's folder

**New workspace…**, **Insert before…** and **Insert after…** ask for a folder as well as a name. Claude sessions for the workspace's tasks start there, unless a task has had a session already (it keeps that session's repo) or is a subtask (its parent's repo comes first). The folder box fills in as you type the name: a folder in your repos folder whose name matches, or a new one named after the workspace, made when you press OK. The line under the box says which. Its list shows the folders already there, Browse… picks any other, and an empty box means no folder.

On a workspace that exists, right-click its row for **Folder…**, or **Folder: *name*** once it has one. It opens a list of the folders its tasks could start in: its own folder, ticked, then the guesses from earlier sessions and open VS Code windows. Pick a guess and choose **Always start here** to make it the workspace's folder, or **Don't offer this** to drop it. The ticked folder has **Clear folder**, which goes back to guessing. **Choose a folder…** picks any other folder, trusts it for Claude Code and opens a terminal running `claude` there. **Offer hidden folders again** brings back what you dropped. While a workspace has a folder, its new tasks start there without asking.

The repos folder is one place for all workspaces. Until you make a workspace with a folder, Deskbar guesses it from where your Claude sessions have run (the folder most of their repos sit in), or uses `%USERPROFILE%\source\repos`. After that it is the folder your last new workspace's folder sits in. `deskbar.cmd create <name> --folder <path>` sets a workspace's folder from a script, on a new workspace or one that exists, and `--folder ""` clears it; it stores the path and does not make the folder.

A folder Claude Code has never been told to trust cannot start a background session. Picking the folder to start Claude in counts as your yes: when you pick a folder from the start's list, or with **Choose a folder…**, Deskbar marks it trusted in Claude Code's own `.claude.json` before the start, as **Folder…** does for a workspace. A task's only folder, which it starts in without showing the list, is not trusted for you, since you never saw it; nor is a folder named through `deskbar task start`. When the folder is not trusted, or Deskbar cannot write the yes (Claude Code has never run on this computer, so it has no `.claude.json` yet, or the folder is your home folder), the start fails as before. Claude's message then goes into the task's thread, and Deskbar offers a terminal in that folder where you answer the trust prompt, and the sign-in if Claude Code asks for it. The Claude in that terminal is the task's own session: once you have answered, it joins the task and starts on it, so nothing has to be started again.
A task's thread lists its sessions, newest first, with when each joined and whether it is working, idle, ended or expired. Open on a line does what the double-click does for that session. An expired session is one whose transcript Claude Code has deleted (after 30 days by default), so it has no Open.

## Tasks keep their sessions running

A task that is open (backlog, in progress or waiting on you) is meant to have a session running. A reboot, a sign-out, a crash of Claude Code's background daemon or a closed VS Code session ends sessions, and Deskbar resumes the ones on open tasks, one every five seconds, a cut-off turn told to continue. Each resume adds a line to the task's thread.

Deskbar waits two minutes first. Nothing is resumed in the first two minutes after Deskbar starts, and a session that has gone from Claude Code's list is resumed only once it has been gone for two minutes. VS Code brings its Claude panels back by itself after a restart, an update or a window reload, and a resume in that gap would start a second copy beside the one VS Code reopens. So after a reboot the sessions come back when Deskbar next starts, two minutes in. Right before each resume Deskbar reads the list again, and a session that is back by then is left alone.

A turn you stopped yourself with Esc is not continued: the session is resumed and waits for you. A session you cleared with `/clear` is never resumed, because that conversation is over; the fresh one that `/clear` starts takes its place on the task.

Marking a task done lets its session go: a done or closed task is never resumed. Reopen the task and it is looked after again.

Deskbar gives up on a session when it has been resumed three times in ten minutes, when its transcript is gone, when no folder is known for it or when the resume fails. It says why once, in the thread, and the task waits on you with the reason as its question. It does not try again by itself. Set the task's status (to in progress, say) and the next check tries again. Double-clicking the task also clears the give-up once its session is back: the task goes back to in progress and the count of resumes starts afresh.

### Your usage

A faint line at the foot of the bar's task list, above the All tasks and Manager buttons, shows how much of your Claude usage limit is gone: `5h 44% · 4h33m` on the left for the five-hour window and the time left until it resets, `week 7%` on the right. Each figure, the five-hour one and the week's, turns bold yellow from 70% and bold red from 85%, on its own: a full week beside a quiet five-hour window shows a faint `5h` and a red `week`. Once the week is coloured it also says how long until it resets, as in `week 78% · 2d4h` (hours and minutes under a day). Below 70% it stays the bare `week 7%`. The times left stay faint. Hover it for both windows in full and the time they were read. It counts everything on your account, claude.ai and other computers included, because it is Claude's own meter and not a sum of this PC's transcripts. While a window's limit holds, the line says `limit for` and how long until it lifts. Once a window's reset time has passed it shows 0% until the next reading. The line shows in the Inbox look of the bar, and only after the first reading.

Once Deskbar has read the session list, the same line also shows `3/8` between the two windows: the task sessions running now over the most you let Deskbar run at once. While the usage pace shows on the line (`pace 3 of 8`), Deskbar runs fewer than that most for its own work, and the pace follows the most you set. The minus and plus after it lower or raise that most by one, at once, with nothing to apply. When the five-hour figure turns yellow, one click on minus makes queued resumes wait instead of spending the window. Minus stops at 1. Your own starts and comments are never held, so the count can pass the most. It is the same setting as **Run at most ... task sessions at once** in Manage and `deskbar.cmd claude-max-sessions`.

Deskbar reads the meter with one tiny Haiku request (about $0.0006, no session kept): once when it starts, every minute while any Claude session is working (so a window climbing a point a minute cannot get far between readings), every three minutes while work waits for a free slot, about every half minute once the five-hour window is past 85%, right after a window resets, and every five minutes while a session is stopped on the limit. When nothing runs and nothing waits it does not ask, which also keeps a request from starting a new five-hour window at a quiet moment. An hour with sessions working is about 60 readings, under four cents, so a ten-hour day is about 36 cents; an hour spent past 85% adds about 60 more, about four cents. The request never counts as one of your running sessions. `deskbar.cmd usage` prints the last reading. The reading is only shown for now; a later version paces Deskbar's own resumes and starts by it.

#### The usage investigator

`deskbar.cmd usage investigate` (with an optional note) asks Deskbar to look into what is spending your usage. It adds a task called "Usage alarm" with the time, in your Deskbar workspace, and writes a digest of the five-hour window as the first line of its thread: which sessions spent the most, what woke each of their calls, and how much went on reloading big conversations. Then it starts one small Sonnet session in its own folder to read the digest and the transcripts. That session can read and use a few `deskbar.cmd` commands, and nothing else: no editing, no web, no other tools.

If nothing looks wrong, the investigator writes what it found and marks the task done. If something does, it asks you on the task, with at most three choices (stop the session that loops, say), and tells the manager, which wakes even within its usual 30-minute gap and puts the alert to you. With no manager running today, the task is marked urgent instead. Once its question is up and it has been idle for a minute, Deskbar stops the investigator. Your answer on the task brings it back.

Only one investigation is open at a time: asking again while one is open adds a line to it. After one closes, the same kind waits an hour and another kind a quarter of an hour, unless you ask by hand. No more than four investigator sessions start a day (`deskbar.cmd usage-investigations-per-day`; 0 gives the digest and no session), and `deskbar.cmd usage-investigator-model` picks another model. You can start an investigation yourself, and the usage alarm starts one when usage climbs too fast.

#### The usage alarm

Every 30 seconds while a Claude session works, when Deskbar works out your usage from this computer's transcripts, it also checks six signs that something is spending it too fast. When one of them goes over its threshold, Deskbar hands it to the usage investigator, which opens an investigation (or adds a line to the open one, or waits out its gap). A sign that stays over its threshold trips once, and can trip again after it has dropped back.

| Sign | Trips at | What it counts |
|---|---|---|
| `fast-burn` | 15 | points of the five-hour window spent in the last 15 minutes |
| `reload-storm` | 5 | calls in the last 10 minutes that wrote a whole conversation of 100K tokens or more to the cache |
| `runaway` | 6 | points the most expensive session (its subagents included) spent in the last 15 minutes |
| `empty-wakes` | 3 | Deskbar's own wakes in the last 30 minutes that ended within 7 calls and still cost a point or more |
| `early-limit` | 95 | the five-hour reading (100 when the limit refuses), while more than 90 minutes are left to the reset |
| `spent-elsewhere` | 10 | points the meter rose between its last two readings beyond what this computer's sessions spent |

`deskbar.cmd usage-alarm` prints each sign's value now, its threshold and whether it is tripped. `deskbar.cmd usage-alarm fast-burn 20` changes a threshold, `off` turns a sign off, and `default` puts the threshold above back. `deskbar.cmd usage-alarm test runaway` trips a sign by hand, to see what the investigator does with it. The thresholds are first guesses; with tracing on, the trace log has every sign's value every five minutes and whenever one trips or clears, to move them by.

#### The hold

When `reload-storm` or `early-limit` trips, Deskbar holds its own work as well: the usage pace drops to 0, so nothing of Deskbar's own starts or resumes (queued starts, keep-going resumes, comment deliveries, the manager's event wakes). Your own starts, comments and clicks are not held, and a session that is already working is not stopped. The bar's usage line says "held", and its tooltip lists each sign that holds it, when it tripped and what it measured. The other four signs do not hold: `runaway` and `empty-wakes` are about one session, `spent-elsewhere` is not this computer's doing, and `fast-burn` is usually a lot of real work. Holding a fast burn would only move the same work half an hour later, and the usage pace already slows Deskbar's own starts as the window empties. A fast-burn trip still goes to the investigator, so a burn that is a bug still gets looked at.

#### Waiting, stopped at the reserve, and held by you

A task Deskbar is holding back says why on its status line, with the time it waits for: "Waits to start: usage pace allows 1 session now, 6 at most", "Waits to resume: usage held until 14:30", "usage reserve until the 16:10 reset" or "week reserve until Fri 09:00". Past 85% of the five-hour window (90% of the week), Deskbar stops the background sessions it woke itself, at once and with no wrap-up turn, and their tasks say "Stopped at the usage reserve until" the reset. That includes sessions you woke before the window reached 85%: only what you start or answer after that keeps running.

Past the line, your own start or comment asks you first. Start Claude on this, an add box's start, a session line's Clear, Reevaluate, Wake now on a recurring task, and a comment or answer button on a task a session works on each open a box saying where usage stands and what it would wake, with No as the default. Yes goes as before and keeps running past the line. No does nothing: the start does not go, and your comment stays in its box, unsent. From an add box, No still adds the task, as a note with no session, and shows it the way a start would (its own window, or the tasks panel), so you can start it later. Open Claude does not ask, since it only opens the session's terminal, and neither does Start anyway, which is already your choice to go past. After the reset each stopped session is told what happened and carries on. A start that was waiting when Deskbar closed keeps its place: after the restart it waits again, in its task's folder, and goes when the pace lets it. When the task could start in more than one folder, its thread says the start was dropped, so you can start it again.

A note never starts by itself, however much room there is: Deskbar only starts what you ask it to. To have one start without waiting at it yourself, pick **Start when there's room**, right under **Start Claude on this** in a note's menu on the bar or in the tasks panel. It asks for the folder as Start Claude on this does, then starts at once if the pace has a free slot and no other start waits. If not, the line says "Waits to start" and why, and it goes once a slot frees, in the same order as Deskbar's other waiting starts. When it goes it runs in the background: no terminal opens. A start that fails tells you in a message box, as Start Claude on this does. It asks nothing past the reserve, since waiting is what it is for. Like any waiting start, it keeps its place across a restart only when the task has one folder to start in. Its command is `task start <id>`, with `--folder` where there are several.

Three items in a task line's ⋯ menu in the tasks panel override this:

- **Start anyway** shows on a task Deskbar is holding back. It starts or resumes the task now, past the pace, the reserve and any hold. A task with a session is asked to check where it stands and carry on.
- **Hold** shows on a Claude task with a background session or a waiting start. It stops the current turn at once, drops a waiting start, and holds the task with "Held by you since Mon 19:20: Start anyway or a comment carries on". Nothing of Deskbar's wakes a held task, the reset included, but keep-warm still keeps its cache warm. It carries on when you choose **Start anyway** or comment on it yourself. A comment the manager passes on for you does not lift the hold: it waits, the thread says so, and it goes once the hold is gone. A session in VS Code or a terminal cannot be held from Deskbar.
- **Hold until the limits are back** shows under Hold while something limits Deskbar's own work: usage is inside the reserve, or the pace has no slot for it. It stops the turn the same way, and the task says "Held by you until the usage limits are back (since 19:20)". Once usage is out of the reserve and the pace has a slot, the session is told to carry on, as after a stop at the reserve. **Start anyway** or your own comment carries it on sooner. On a task already held, either Hold switches it to that kind of hold.

Their commands are `task start <id> --anyway`, `task hold <id>` and `task hold <id> --until-limits`. A plain `task start <id>` on a held task is refused, and says to use `--anyway`. The manager session knows them and uses them only when you tell it to. When you give the limits as the reason, it holds until the limits are back; otherwise the hold stays until you lift it.

The reply of `task start <id> --anyway` has an `outcome` line saying what went: a new session is starting, the waiting start went, the session was already working, or the session is asked to carry on. Sessions asked to carry on come up one at a time, and one whose conversation is long is compacted first, which takes about 40 seconds. So after a start anyway on many tasks at once, the board shows the later ones as ended for a few minutes. The outcome says how many are ahead of each one. A start anyway counts as your own request, so it waits only behind your own requests and the one being brought up, not behind the manager's or Deskbar's.

The hold ends by itself 30 minutes after no holding sign is tripped any more. An `early-limit` hold ends sooner: the first usage reading after it tripped that shows the five-hour window at least 5 points under the threshold lifts it at once, so switching Claude accounts or having the limits reset lets Deskbar's own work go again within a minute or so. While sessions sit stopped for the usage limits, Deskbar keeps reading the usage every 3 minutes even when nothing else runs, so it sees such a change. `deskbar.cmd usage-hold` says whether it holds and why; `deskbar.cmd usage-hold off` lets go at once, and a sign that is still over its threshold then does not hold again until it drops back and trips anew. The investigator can offer letting go as one of its choices. Work that waited is not lost: it starts as soon as the pace allows. A restart forgets the hold, and a burst still going trips it again on the first sum. `usage-alarm test reload-storm` holds like a real trip, to try it.

The waiting line names what holds it: "Waits to resume: usage held (reload-storm) until 20:36". While a holding sign stays tripped the hold's end moves forward on every check, so that time can move; the usage log below records each move of five minutes or more and why.

The bar's footer counts tasks started anyway apart from the rest: `8/6 +6 anyway` instead of `14/6`, and its tooltip names them. They still take slots, so Deskbar's own starts wait until fewer than the cap run. A task stops being counted apart when its session ends its turn or the task closes.

#### The usage log

Every usage and throttling decision is one line in the usage log, with when and why: each meter reading that moves a whole percent or resets, each pace change, each alarm trip, the hold starting, moving its end and ending, each task held back and let go (with the line it waited under and for how long), each of Deskbar's messages held for a slot and let go, each start anyway, each keep-warm ping and what it cost, each compaction before a resume, and each wake. `deskbar.cmd usage log` prints the last two hours, oldest first in local time:

```
20:06:12  alarm      Usage alarm: reload-storm, 5 cold reloads of 100K tokens or more in 10 minutes
20:06:12  hold       Hold on for reload-storm: Deskbar's own starts, resumes and messages wait until 20:36. ...
20:06:40  waits      Chat live progress waits: Waits to resume: usage held (reload-storm) until 20:36
20:09:43  anyway     Started anyway, past the pace (pace 0 of 6, held): Chat live progress; its session is asked to carry on
```

`--since 30m`, `2h` or `1d` reads further back, `--task <id>` keeps one task's lines and `--kind <kind>` one kind (`reading`, `pace`, `alarm`, `hold`, `waits`, `goes`, `message`, `anyway`, `keep-warm`, `compact`, `wake`). The log is always on and keeps 14 days in `usage.log` in Deskbar's folder.

## Recurring tasks

A [recurring task](tasks.md#recurring-tasks) starts a fresh Claude session at each time it is due. Deskbar starts it in the background, in the task's folder, on Sonnet unless the repeat names another model, and it opens no window and takes no focus. The session reads the task, does the work, comments and marks the task done. About a minute after it goes idle Deskbar stops it, unless you have it open in a window, so finished runs do not pile up in `claude agents`.

A time that comes while the last run is still going is skipped. After sleep or shutdown nothing is caught up. **Wake now** starts a run at once. A comment you post between runs starts a fresh run too, but only once the last run's session has been stopped, about a minute after it goes idle; until then the comment goes to that session. If the folder is gone or a run cannot start, the task asks you once. A repeat can be set or ended from a script with `deskbar.cmd task repeat`. A task's own session may set its task's repeat or turn it off (`task repeat ... --session <id>`). The manager may set a repeat on any task by its id, but it may not turn one off.

## Settings

The setting is **Teach Claude Code about Deskbar**, in the Deskbar on this PC section of Manage's Settings tab. With Claude Code installed (there is a `.claude` folder in your profile) and the box ticked, Deskbar keeps two things in place:

- A skill at `%USERPROFILE%\.claude\skills\deskbar\SKILL.md`, rewritten when Deskbar updates.
- Two hooks, Notification and Stop, in `%USERPROFILE%\.claude\settings.json`, beside any hooks you already have. They run `%APPDATA%\Deskbar\claude-hook.cmd`, which hands the hook's details to `deskbar.cmd claude-hook` and always exits 0. When Deskbar is not running the hook prints nothing and the session carries on.

Under it, **Claude Code sessions keep their tasks in the task list** adds three more hooks, SessionStart, UserPromptSubmit and SessionEnd, running `%APPDATA%\Deskbar\claude-task-hook.cmd`. It is on by default, can be used only while the box above is ticked, and `deskbar.cmd claude-tasks on|off` sets it from a script. Unticking it takes out only those three and their script. The same script also runs on a few tool events (Claude's multiple-choice dialog, `gh pr create`) and on PermissionRequest and Elicitation, where it only notes what a dialog that is opening is about, so the task's question can name it; it never answers a dialog. While it is on, the skill also has a "Your task" section with the rules above.

While it is on, Deskbar also keeps one permission rule in the same file, under `permissions.allow`: `Read(//c/Users/<you>/AppData/Roaming/Deskbar/task-images/**)`. That folder holds the pictures you paste into tasks (see [Tasks](tasks.md#the-tasks-window)), and it is outside every session's own folder, so a session in Claude Code's default permission mode would otherwise stop and ask you before reading one. The rule lets sessions read that one folder and nothing else; your own rules stay as they are, and unticking the box takes the rule out again.

### A sound when a task asks you something

**Play a sound when a task asks you something** is off until you tick it (`deskbar.cmd question-sound on|off` from a script). Ticked, Deskbar plays Windows' notification sound once when a task starts waiting on you, asks you a different question, or shows a permission question. It is the sound set for "Notification" in Windows' sound settings, so it follows your volume, and setting that sound to (None) silences it. Several questions arriving within a few seconds ring once. The same question asked again while the task waits, a question reworded in place, a snoozed task, and the questions already open when Deskbar starts or when you tick the box stay quiet. A snoozed question rings when its snooze ends, and a question that comes back after you replied rings again. The manager's own questions do not ring.

### Permission questions on the task's page

Under the tasks box, **Answer Claude's permission questions in Deskbar** is off until you tick it (`deskbar.cmd claude-permissions on|off` from a script). Ticked, with Claude Code 2.1.332 or newer, Deskbar adds a PermissionRequest hook to `%USERPROFILE%\.claude\settings.json`, running `%APPDATA%\Deskbar\claude-permission-hook.cmd`, and takes only that entry out again when you untick it.

When a session is about to ask whether it may run a command or edit a file, and its task is open, the question also shows on the task's page in the Inbox view: a card at the page's bottom with the whole command or file path, nothing cut off (a long one folds by whole lines behind "Show all"; hidden or direction-changing characters show as marks like ⟨U+202E⟩), and the same choices the terminal's dialog offers, in its words: **Yes**, a **Yes, and ...** for each rule or folder Claude Code suggests (such as "Yes, and don't ask again for: git init *", saved where Claude Code would save it), **Yes, and switch to auto mode** for a shell command while the session is not in auto mode, and **No**. Then **Answer in the terminal**. The terminal's reason line ("A variable in this command can't be checked before it runs") is not passed to Deskbar, so the card cannot show it. The line wears a shield with a keyhole, first under Needs you, and on the bar its second line says "Asks permission". This works for every session with a task: a background one, one in a terminal and one in VS Code. The session's own dialog is there the whole time, so you can answer there instead; the card then goes within a few seconds, once the session moves on.

Only you answer, in Deskbar's window: a click on a button, or a button you reached with Tab and pressed with Enter. No single key answers, and no `deskbar.cmd` command can. The hook gets a one-time code from Deskbar that is never written to a file before your click, so another program cannot write an answer the hook would take by watching files; a program running as you that can read other programs' memory could still learn it, which Deskbar does not guard against. The hook also makes sure it is talking to Deskbar itself before it takes a code: the program answering on Deskbar's control pipe must be Deskbar's own executable, so another program that takes the pipe's name while Deskbar is closed or starting gets nothing and the terminal asks. A program running as you that can replace or patch Deskbar's executable, or inject code into it, is out of reach of that check. When a session asks again, its older question leaves the page, so a click always answers the question the session is waiting on. Whenever Deskbar cannot show the question (closed, restarted, the Inbox view off) the hook says nothing and the terminal asks as before. Nothing about a question is written to Deskbar's trace. If you have PermissionRequest hooks of your own, Claude Code runs them as well and takes whichever answers first.

### Claude's multiple-choice questions on the task's page

With the same box ticked, Claude's multiple-choice dialog (the one with numbered options and tabs across the top) shows on the task's page too, as a card where the permission card would be. All of its questions are listed one under the other. Each one shows its short header, the question, and its options with their descriptions. Claude's suggested option carries a green **Recommended** tag. Click an option to pick it. A question that takes several answers has square boxes instead of round ones. When Claude drew a preview for an option, it opens under the option once you pick it. Under the options, **Other** takes an answer in your own words. **Send answers** turns on once every question has an answer and sends them to the session, which carries on as if you had answered in the terminal. **Answer in the terminal** hands the dialog back.

You can also just write a reply in the page's comment box while the card is up. It goes to the dialog as the answer to every question you have not picked on the card, so it is not left waiting in the chat while the session is stuck on the dialog. Once the dialog is answered, on the page or in the terminal, the chat gets a Deskbar line with what was picked. The task stays under Needs you with the dialog's question, not under "Asks permission".

### Claude's plan on the task's page

With the same box ticked, a session that worked in plan mode puts its plan on the task's page when it asks for your approval ([Deskbar task 8dbbaa0b](https://deskbar.app/task#8dbbaa0b-7c19-4c56-a240-d9410000889c)). The card shows the whole plan, formatted as Claude wrote it, and the terminal dialog's three answers:

- **Approve**: the session leaves plan mode and starts on the plan. It asks before each edit, as usual.
- **Approve and accept edits**: the same, and the session edits files without asking from now on, also after a restart.
- **Keep planning**: write what should change in the box above the buttons first; the button turns on once the box has words. Claude reads your note, reworks the plan and asks again, and the new plan comes back on a new card.

**Answer in the terminal** hands the dialog back; the task's question stays until you answer there. The terminal's own dialog stays up the whole time, so you can still answer there, and whichever answer comes first counts. The task waits under Needs you with "Approve Claude's plan" and the plan's first line. Once you answer on the card, the chat gets a Deskbar line saying what you chose, with your note when you asked for more planning.

A comment written in the page's comment box while the plan waits is posted as a comment. It does not answer the plan; only the card's buttons do.

Some of Claude Code's prompts cannot be answered from Deskbar, because no hook can see them: "Session paused" (pick a fallback model or use credits), a sandboxed command asking for network access, Claude asking to use your browser or computer, and anything Claude Code asks before a session starts, such as trusting a folder or approving a project's MCP servers. For those the task says "Answer in the session" and the terminal is the place.

### Your comments wake the session

While it is on, a comment you post on a Claude task reaches that task's session and wakes it if it sits idle, so you can hand it a screenshot or a correction from the tasks panel without finding its window. A comment goes to one session: the task's live one, or else its newest. How it gets there depends on the session:

- Running and idle: within a few seconds it takes a turn with your comment, pictures included, as its message.
- Running and busy: your comment arrives at its next step, as soon as whatever it is running finishes, the way a message typed in its terminal does. That holds for every comment you post during a turn, not only the first.
- Not running (its window closed, the machine restarted, or Deskbar stopped it because its task was done): Deskbar resumes it in the background with your comment. Double-click the task to open it.
- None left to resume (their conversation has expired, or the folder they ran in is gone): Deskbar starts a new session on the task in the background, in the repo its last session worked in, and says so in the thread. The new session reads the thread first, so it finds your comment and what the earlier sessions did. A session started any other way on a task that has had one, the Start button included, also reads the thread first.

A comment on a done task wakes its session too; if the comment is more work, the session puts the task back in progress, and if it only asks about the finished work, the task stays done. Only your own comments wake a session: a session's comments, Deskbar's own lines, an edit, and a `task comment <id>` run from inside a Claude session do not.

It works through a third hook on Stop, `claude-wait-hook.cmd`, which Claude Code lets run on after each turn (`"asyncRewake": true`, with a timeout of 30 days). The script asks Deskbar once where the session's inbox is, then checks every two seconds for a file in `%APPDATA%\Deskbar\claude-inbox`, where Deskbar puts your comment; when it finds one, the session wakes with it. It keeps waiting through a Deskbar restart. Deskbar adds this hook only for Claude Code 2.1.322 or newer, which it checks with `claude --version` when it starts: an older one might not run the hook in the background, and would then sit waiting after every turn. If a background session sits idle for longer than 30 days, Deskbar stops it and resumes it with your comment instead; a terminal or VS Code session idle that long gets the comment at its next turn. Whether a VS Code session wakes the same way as a terminal or background one is still to be confirmed; if it does not, it reads your comment at its next turn.

The waiter hands over one message and ends, and the next one starts only when the turn does. So a comment that arrives while the session works goes into a file of its own in `claude-inbox`, `<session id>.now.md`, and the session has a PostToolUse hook, `claude-mail-hook.cmd`, which runs after each of its tool calls. It looks for that file and calls Deskbar only when one is there; then Deskbar hands the comment to the session right after that tool's result. If the turn ends before another tool call, the next waiter takes the comment over and wakes the session with it. The look costs about 12 ms a tool call. A tool call a subagent makes leaves the comment for the session itself.

While sessions keep their tasks, Deskbar reads Claude Code's list of running sessions (`claude agents --json`) every 15 seconds, and that list decides which of a task's sessions are running. A session the list has shown for two minutes that no task knows gets a task, named after the session, on the workspace of the VS Code window showing its folder (with no such window, the workspace of the latest task worked on in its repo), if its hooks have told Deskbar since it started that someone is at it (a session start or a prompt). The list shows a `claude -p` run like a person's session, so this is what keeps scripted runs off the board; the cost is that an idle session nobody has typed into since Deskbar started gets its task at its next prompt. The two minutes give a session started by hand its first turn, in which it joins or creates its own task; if it joins one later anyway, the task Deskbar made for it is deleted, unless you changed it: renamed it, moved it, flagged it, linked it to a goal, set its status, assigned it, gave it a description or commented on it. When no session of an open task (backlog, in progress or waiting on you) is in the list, and its latest one has been gone for two minutes, Deskbar resumes it in its own folder with `claude --bg --resume`, one session every five seconds so a reboot does not start twenty at once, and adds a line to the task's thread saying when. A session whose last turn was cut off is resumed with a message telling it to continue. A resume that fails, for example in a folder Claude Code was never told to trust, puts Claude's own message in the thread and is not tried again: its task waits on you until you act on it. A session that stops again straight after three resumes in ten minutes, or whose transcript is gone, is left alone, and its task waits on you with the reason until you act on it. A list that cannot be read changes nothing, and Manage says why in a line under the resume box until the list reads again.

When a task is done or closed, Deskbar stops its background session once it has sat idle for a minute, so finished sessions do not pile up in memory. Stopping keeps the conversation: the thread says when it was stopped, and opening the task resumes it. A done task's session keeps running while its window is open, because you may still be reading its last reply; close the window and it is stopped. Closing the task stops it even with the window open, and the window closes with it.

Under the tasks box, **Resume the sessions of open tasks after a restart or a crash** turns the resuming off and keeps the rest: the list is still read and unknown sessions still get tasks. `deskbar.cmd claude-resume on|off` sets it from a script. Claude Code deletes a session's transcript after 30 days by default, and an ended session cannot be resumed without it; raise `cleanupPeriodDays` in `~/.claude/settings.json` to keep them longer. Deskbar never changes that setting.

The task hooks have a script of their own so that going back to an older Deskbar is harmless: an older version does not know that script, leaves it alone, and refuses what it asks for, so nothing blinks and the session reads nothing.

The first time Deskbar changes `settings.json` it keeps the original as `settings.json.deskbar-backup`. It leaves a `settings.json` that has comments in it alone.

Untick **Teach Claude Code about Deskbar**, or run `deskbar.cmd claude-skill off`, and the skill and all of Deskbar's own hooks are removed. Your other hooks stay as they are.

## The manager session

The **Manager** button, at the end of the row under the bar's task box, opens a background Claude session that looks after the whole board rather than one task. Ask it what needs you or what is stuck, or tell it what to pass on. It reads the board with `task overview` and `task show`; the overview opens with the machine's load and the tasks Deskbar holds while the machine is busy, so it can say why a session waits. It acts only through `deskbar.cmd task` commands, plus `deskbar.cmd report` for a problem report. A comment it leaves on a task wakes that task's idle session. When it passes on your answer to a session waiting on you, it quotes you after "The user says:", and only those words count as yours. A comment that opens with "The user says:" carries your own instruction, so the usage pace does not hold it: it wakes the session at once, as your own comment would, even when you tell the manager to pass one instruction to many tasks. A session stopped on the usage limit still gets it after the limit resets, and a task you held keeps it until you lift the hold. Any other comment of the manager's waits for a free slot under the pace like Deskbar's other work, and the task's thread gets a line saying so ("The manager's comment has not reached the session yet"). Held comments live in Deskbar's memory, so a restart of Deskbar drops them. When you tell it to, it closes tasks that are already done ("close all tasks that are done"), one at a time with `task close`, but not a recurring task, which sits done between runs. It cannot delete or finish a task, close one that is not done, or edit or settle a comment: those are yours, and it says so and asks you. It runs on Fable, has no file, web or timer tools, and does nothing until you write to it.

The manager starts with Claude Code's Remote Control on, so it appears as "Deskbar manager" in the Claude app on your phone and you can talk to it away from the desk, the keyboard's microphone included. It is the only session that does: the sessions Deskbar starts on tasks are started with Remote Control off, even when your Claude Code settings turn it on, so the phone's list holds the manager and not every task. A session started before this, with Remote Control on, keeps it when it is resumed, because a resume cannot change it without starting a copy.

When you are away from the computer, the manager brings your tasks' questions to the phone. Away means 30 minutes with no keyboard or mouse, or the screen locked. A question a task asks after you left is handed to the manager, which lists it in its chat with the task's title and short id and the question in full, links included. Questions that come close together arrive as one list, about a minute after the last of them. Answer in the same chat ("2: go ahead"), and the manager puts your words on that task, where its session takes them as your reply. Merges and deploys are still yours to do, through the link in the question. At the desk nothing changes: the bar shows the questions and the manager does not repeat them. Ask the manager "what's waiting on me?" at any time, from either place, for the questions you have not answered yet. This works with the manager you opened that day; Deskbar does not start one just to pass on a question, and it holds the questions back while Deskbar's own work is paused by the usage pace.

When the manager needs a decision only you can make, such as whether two tasks are the same job or which of several waiting things comes first, it asks you. Its question shows as a violet line at the very top of the bar's task list and of the tasks panel, above every task's question, and it stays in sight when the list scrolls. There is only ever one; a new question replaces the old. Click the line to open the manager and answer it there. Opening the window alone leaves the line in place; your reply clears it, and if your reply leaves the question open the manager asks again. Every task's own question still comes straight to you: the manager does not vet them.

The same line tells you when the manager has answered you. Write to it and look away, and once its reply is finished the line reads **Manager answered** with the first line of the answer, so it waits for you at the top of the Inbox and of the bar's task list, and the manager's icon glows. Click it to open the manager and read the rest. Opening the manager, bringing its window forward or writing to it again clears it. If its window was in front while it replied, you saw the answer arrive and no line appears. Its replies to Deskbar's own wakes leave no line either. While the manager has a question open, the question keeps the line.

You can point the manager at a task by opening it. "The current task", "this task" or "the open task" in your message means the task whose page is open in the Inbox when you send it: Deskbar adds a line to your message naming that task, so opening another task while the manager reads it does not change which one you meant. With the tasks panel closed or showing a list, no task is named and the manager asks which one you mean. A message from the Claude app on your phone names the task open in the Inbox on the computer, so close the page before you leave if you will talk about other work.

Tell the manager to report a problem with Deskbar, from the desk or the phone, and it files the same report **Report a problem…** sends: what happened, in your words and then what it saw, with a debug dump of that moment. The report window opens on your screen already sending and shows the reference number, or the saved copy and **Try again** if it could not be sent. It sends one only when you ask. A manager started before this came in learns it from its next fresh start.

There is one manager a day. A click opens a window on it and brings that window forward when it is already open. The window docks in a full-height column just inside the tasks panel, or just inside the bar while the panel is closed, and other windows keep clear of it as they do of the panel. It is pinned to every desktop, so it follows you from workspace to workspace and sits in the bar's pinned row. Drag its inner edge to change its width, which is remembered; dragged by its title bar it goes back to its place, and closing it gives the space back. It has Claude's icon in violet, where a task's session has the plain one, a violet ring while it has focus, and its icon glows while the manager's question waits on you. When it has ended, the click resumes it. The next day a click stops yesterday's (unless it is still in the middle of a reply) and starts a new one. It runs in a folder of its own, `%APPDATA%\Deskbar\manager`, so it never counts as a task's session and is never adopted as one. The first start on a machine finds that folder untrusted, and Deskbar offers a terminal there for you to accept Claude Code's trust prompt; click **Manager** again once you have. Like **Start Claude on this**, it needs **Claude Code sessions keep their tasks in the task list**.

The manager's page has **Compact** and **Clear** at the right of its title once today's manager has a conversation, as a task's session lines do. **Compact** summarises the manager's conversation and lets it carry on from the summary, so its next wake reads far fewer tokens. A running manager is stopped, compacted and resumed. It is refused while the manager is in the middle of a reply, and while the manager's window is open, since the stop would close it (type `/compact` there instead). **Clear** stops today's manager and starts a new one in its place, which reads the board afresh, and the page's chat starts empty. It works even while the manager is replying, so it is also the way out of a reply that runs on. If the old manager is still running after its stop, no new one starts. A failure says why in a message. Deskbar already compacts a big manager on its own once it has sat unused for an hour; **Compact** does it now, whatever its size.

## From a script

A session that has just set up a git worktree can give it a workspace and move the editor there:

```powershell
& "$env:APPDATA\Deskbar\deskbar.cmd" move wt-login --create --group EC --title wt-login --wait 20
```

Or start the editor straight into the workspace, without taking you along:

```powershell
$ts = "$env:APPDATA\Deskbar\deskbar.cmd"
& $ts start wt-login --create --group EC --cwd C:\src\login -- code .
```

`open <link>` is for a session or a terminal inside VS Code. It finds the VS Code window whose folder holds the caller's folder. When that window is in a workspace you are not looking at, the link gets a new window of your default browser there, and you stay where you are. Otherwise the link opens as usual.

`task add` with no `--workspace` puts the note on the caller's own workspace:

```powershell
& $ts task add "Wait for CI"
```

The double-click, "Start Claude on this" and a thread's Open have script forms too. `task start` without `--folder` starts only where exactly one folder is known; with several it names them and starts nothing. Unlike the menu item, `task start` opens no window: it is mostly other sessions and the manager that run it, while you are busy with something else, so the session runs in the background, a failure lands in the task's thread, and **Open Claude** on the task's line (or `task open-session`) shows it when you want to watch:

```powershell
& $ts task go <id>
& $ts task start <id> --folder C:\src\login
& $ts task open-session <id> <session id or short id>
& $ts task compact-session <id> <session id or short id>   # a session line's Compact
& $ts task clear-session <id> <session id or short id>     # a session line's Clear
```

The [manager session](#the-manager-session) has a script form too, and so does its view of the board:

```powershell
& $ts task manager          # what the Manager button does
& $ts task manager compact  # what the manager page's Compact does
& $ts task manager clear    # what the manager page's Clear does
& $ts task overview         # one line per open task
& $ts task show <id>        # one task in full, thread included
```

A session's own task forms carry `--session` with the session's id, which the start-of-session message gives it. Every form but `join`, `new` and `later` acts only on that session's own task.

Free text (a title, a status line, a question, a comment) goes on stdin, with `-` in its place: `deskbar.cmd` hands its command line to cmd, which can run part of a text with quotes or `& | < >` in it as a command. In Git Bash, where Claude Code runs its commands, that is a heredoc:

```bash
"$APPDATA/Deskbar/deskbar.cmd" task comment - --session <id> <<'EOF'
**Found it**: the guard ran twice
EOF
```

From PowerShell, pipe the text in:

```powershell
'Tasks board' | & $ts task new - --session <id>          # or: & $ts task join <task id> --session <id>
'waiting for CI' | & $ts task status-line - --session <id>
'OK to merge?' | & $ts task ask - --session <id>          # waits on you, and the workspace blinks
"OK to merge?`n--options`nMerge it`nNot yet" | & $ts task ask - --session <id>   # the same, offering two answers (up to 4, each up to 40 characters)
& $ts task answered --session <id>                        # the question is settled: back to in progress, the blink stops
& $ts task done --session <id>
'Rename the guard' | & $ts task later - --session <id>    # a note on the session's workspace, related to its task
'Split the docs' | & $ts task subtask - --session <id>    # a subtask of the session's own task, its own session started at once (--no-start: none)
& $ts task family --session <id>                          # its task's parent, siblings and their sessions
```

On a machine with the Microsoft Store copy, `deskbar` is on the PATH, so `deskbar windows` and `deskbar help` work from PowerShell, cmd and Git Bash.

## Related

- [Driving it from scripts](scripts.md) has every command.
- [Switching workspaces](switching.md) and [Quick find](quick-find.md) are the two ways to get to a session.
- [The bar](the-bar.md) explains the rows, rings and icons.
- [Tasks](tasks.md) covers the task list a session can add to.
- [Where windows go](where-windows-go.md) covers the launched-by rule and folder memory.
- [Naming windows](naming-windows.md) covers naming editor windows by folder.
- The README's [case for agents and workspaces](../../README.md#agentic-ai-multiplies-the-contexts-it-does-not-replace-them).
