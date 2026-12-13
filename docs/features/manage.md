---
title: Manage
summary: Manage holds every setting, the shortcuts, the time spent per workspace and Deskbar Pro.
order: 13
---

Manage is Deskbar's settings window. Left-click the tray icon to open it.

## How to use it

Manage has four tabs and opens on the first:

- Settings holds every setting, in three sections, and each applies as you change it. The version you are running is at the bottom right.
- Shortcuts rebinds the switcher's chord and quick find's.
- Time reports how long you have spent in each workspace today, this week (since Monday) and over the last thirty days, by group and by workspace, sortable. Only input counts, keyboard or mouse. Two minutes without either is idle, so a workspace left on screen overnight accrues nothing, and a machine that slept is not credited for the gap. Time is counted in fifteen-second slices.
- Deskbar Pro says whether this copy has Deskbar Pro. Without it, the tab has **Get Pro** with the price in your currency (in the GitHub copy, **Open Deskbar in the Store**) and **Check again**, which asks the Store at once, for Pro bought on another PC. With or without Pro, **Report a problem…** is there too, because priority support is what Pro adds.

Workspaces and rules are not managed here. The bar adds, renames, deletes and reorders workspaces. A window icon's menu has **Remember *app*'s workspace**, which decides whether that app goes back to its workspace when it opens, and the title-pattern renames, made with **Rename by title pattern…** and removed with **Restore title**.

## Settings

The Settings tab has three sections, and each change applies at once.

The Deskbar on this PC section has the boxes **Start Deskbar with Windows**, **Check GitHub for new versions** and **Teach Claude Code about Deskbar**. The GitHub copy's autostart records the path of the exe you ran it from, so pick a permanent home for the exe before you tick it. The Microsoft Store copy starts through a startup task instead, and its update box checks the Store rather than GitHub.

The section for the bar has **Dock the bar to the edge of its screen**, the see-through band behind the workspace rows and the bar's top (on unless you untick it; it shows your wallpaper blurred, docked or floating, and keeps 85% of the bar's colour where there is no single picture to show; the strips along the top of each screen show their screen's wallpaper blurred too, and turn flat with it off), what the bottom strip shows, and the sliders:

- how faint the bar goes once the pointer is elsewhere;
- how long it waits before dimming, and how long the dimming takes;
- how long the pointer rests on an icon before its card appears, which follows Windows' own setting unless you untick its box;
- the text size and the icon size;
- the fewest lines the window list keeps;
- how blurred your wallpaper is behind the rows while the bar is docked (**Wallpaper blur**, 8 screen pixels unless you move it).

You choose a slider's value by watching the bar while you drag. **Reset the bar's look to defaults** puts the sliders and the bottom strip back.

The Windows on the desktop section has the outline around the window you are in, which also outlines the window you were in before it in dashes and the one before that in dots, the way the bar rings the workspaces you came from. It also has **Stop apps flashing on Windows' taskbar while Deskbar runs**, and the gap between tiled windows, which takes effect when you press Apply.

**Show the previous workspace on the strips and the taskbar** is in Manage too.

## From a script

Some settings have a command: `see-through on|off`, `previous-workspace on|off`, `claude-skill off`, `claude-tasks on|off` and `claude-resume on|off`. Manage itself deliberately has no command.

## Claude sessions on another PC

A section at the end of the Settings tab pairs this PC with an always-on Windows machine over your private network and shows whether the two are connected. Deskbar sends no Claude credential over it: the other PC needs its own Claude Code, signed in.

Once a server is paired, a task's new session starts on a server first, and this PC takes it only as the overflow. Deskbar picks the server with the most free memory among those that are connected, have sent a load report in the last 45 seconds, are not busy by their own measure and have fewer sessions in a turn than their cap; lower CPU breaks a tie. When none has room, whether a server is down, busy, at its cap or has not reported lately, the start runs here whenever this PC would run it anyway: overflow is on, and its lines are this PC's own machine-busy thresholds and session cap until you set them stricter. Otherwise the start waits, and the task's status line names every machine and why, for example "Waits for a server: IT-PC094 is busy (CPU 92%, memory 61%), VPS-1 is unreachable, this PC is over its overflow line (memory 74%)." A waiting start is placed again every 15 seconds and whenever a server's link or load changes, so it goes to whichever machine frees up first. A server that turns a start away is skipped for that start for two minutes and the next one is tried. Your own click on Start does not wait: it goes to the best server if there is one, and otherwise starts here at once. With no server paired, every start runs here as before.

Each repo can say otherwise with `deskbar.cmd remote run-on <repo folder> <word>`, until Manage gets a control for it. `auto` is the default described above. `here` keeps the repo's sessions on this PC, under its own cap and machine-busy hold; use it for a repo whose work needs this desktop. `server` sends them to any server and never runs them here, so they wait while no server has room. A server's machine name, or one of its labels, sends them to that server only. `busy`, an older word, now means `auto`. `deskbar.cmd remote overflow off` keeps every start under `auto` off this PC, and `remote overflow cpu|memory|sessions <n>` sets a line stricter than this PC's ordinary gates (`default` puts it back); `remote overflow` alone shows them with this PC's readings now, and `remote status` shows for each server whether a start could go there now and why not.

When a task's session on a server ends without setting a status line, asking anything or writing in the thread, the task's line says why it ended, as far as the server knows, and the task asks you where to start it again, with two buttons: **Start again on this PC** and **Start again on** the server's name. The task waits on you meanwhile instead of looking in progress. The first button pins the task to this PC, as `task start <id> --on here` would, and starts it here; the second pins it to that server and starts it there. Starting the task any other way, or a comment that brings the session back on the server, answers the question too.

One task can be pinned to a place of its own with `deskbar.cmd task start <id> --on <where>`: a machine name, a label, `here` or `server`. The pin comes before the repo's word, applies to every later session of the task, and your click on Start does not override it: a task pinned to a machine waits for that machine. `--on auto` takes the pin off. A server's labels are set on the server with `deskbar.cmd remote labels gpu,big` (or `clear`); its OS, `windows` or `linux`, works as a label without being set. The server's listener restarts to send new labels, so the paired PC sees them a few seconds later.

A task that already has a session can move it to another machine without losing the conversation: **Restart on** in the task's ⋯ menu, on its page or its line in the tasks panel, lists each connected server that can take it and, for a session on a server, **This PC**. `deskbar.cmd task restart <id> --on <machine or here>` does the same. The session's work must be on GitHub first. If any folder it worked in (the one it started in, and any worktree it moved into) has uncommitted changes to tracked files or commits that no branch on GitHub has, the move is refused with the reason. A session is also refused while Claude is in a turn (stop it or wait), and while a start or restart of the task is still on its way to a server. Comments on the task wait while the session moves, and reach it once it runs on the new machine. Then Deskbar ends the session where it runs, copies its conversation to the other machine and resumes it there in its repo's clone or worktree, told it moved and to pull. Its later sessions start there too, as `task start --on` would pin them. The task's thread says each step and how it ended. A server that runs an older Deskbar is not offered.

The server needs **Run Claude sessions for another PC** on, a **Root folder for remote work**, and Claude tasks on. It finds or makes its own clone of the repo under that folder, and a worktree on the same branch for a task in a worktree. So the repo must be on GitHub, and the folder pushed with no uncommitted changes to tracked files (untracked files do not count, since the server does not need them): anything else starts on this PC, with the reason in the task's status line. A session there reports to its task on this PC: its status line, questions and pull requests reach the task, and what it reports while this PC sleeps waits on the other PC and arrives when this PC wakes. Its permission questions, Claude's multiple-choice dialog and a plan to approve show as cards on the task's page here, the same cards a session on this PC gets (see [Claude sessions](claude-sessions.md#permission-questions-on-the-tasks-page)). Its steps show on the task's page here as they happen, in the Chat and Terminal tabs, and its cost counts on the task: this PC keeps a copy of the session's transcript, fetched from the other PC every few seconds while the session runs, in `%LOCALAPPDATA%\Deskbar\remote`. Until later steps, it does not take comments or open from this PC. When a question there carries a command with a **Run** button, the command runs on that server, without a window, in the session's folder, and its output and exit code come back to the task; it gets no keyboard, so a command that asks Y/N reads no answer. A task whose session runs there shows the other PC's name in a small outlined chip: on its line in the bar and in the tasks panel, left of the workspace, and on the session's line on the task's page, where the session reads working or idle as the other PC reports it. Hover the chip for the name, and click it to list only the tasks running on that PC; click it again, or the filter's × under the header, to list every task. While a server is paired, the Inbox's workspace row (beside **Everywhere**) also has a chip for this PC and one for each server, with how many tasks run there. Click one to list only those tasks, and click it again to list every task.

The PC that runs those sessions shows them too, because it is often someone's own desktop as well. Its bar has one quiet line at the foot of the task list, for example "2 sessions for DESKTOP-EUMPUNP · 1 working · 3.5 GB": how many sessions run there for the other PC, how many are working now, and how much memory claude and every process it started use. Hover it for the tasks' titles. Click it to open the tasks panel on the Claude tab, where a section "Running for DESKTOP-EUMPUNP" comes after your own lines, in the Claude and All tabs. Each row shows the task's title, its status line (or the question it waits on), its repo and its memory, with a filled dot while it works. Ended sessions stay greyed for a day. Click a row for its details: session, repo, worktree and memory, with **Open Claude**, which opens a terminal attached to the session on this PC, and **Open folder**. Nothing there can be edited: the other PC owns those tasks. `deskbar.cmd remote hosted` prints the same list as JSON.

It has two halves, and one PC can be both.

- **This PC** is the one you work on. **Root folder for my repos** is the folder your repositories live in, and **Apply** stores it. Under it, type the other PC's address in **Server** (for example `100.88.1.2:47821`) and the code it shows in **Code**, then press **Pair**. Once paired, those boxes give way to **Unpair**. They come back when the other PC turns this one down for good, for example after **Forget paired PC** there or when its certificate changed: the status line then ends "Pair again.", and you can pair again right there or press **Unpair**. A status line says, for example, "Connected to WINSERVER, Deskbar 2.6.190. Last heard just now." If a pairing fails, the reason shows under it. This PC always dials the other one; it never waits for a call. This PC can be paired with several such PCs: `deskbar.cmd remote pair <address> <code>` adds another (Manage pairs only the first for now), each gets its own status line with its own **Unpair**, and `deskbar.cmd remote unpair <machine>` removes one. `deskbar.cmd remote status` lists every paired PC with its last load report.
- **Run Claude sessions for another PC** turns this PC into the always-on machine. Windows may ask whether Deskbar may accept connections: allow it. **Root folder for remote work** is where the other PC's repos are cloned. **Listen on** picks the private address to accept connections on, and **Port** the port (47821 unless you change it); **Apply** stores both. Deskbar never listens on every interface, only on the address you pick. **Show pairing code** makes a code that works once, for ten minutes, and shows it with the address to dial. **Forget paired PC** makes the other PC pair again. It runs sessions for one PC: pairing another PC replaces the first. It reports its CPU, memory, disk and Claude sessions to that PC every 15 seconds, and turns a start away while it is busy or while as many of its sessions are in a turn as its cap on running sessions allows.

[Tailscale](https://tailscale.com) is the recommended network: its address is the default when this PC has one, it works across networks, and nothing is opened to the internet. A plain home network address works for two PCs on the same network. The connection is encrypted, and the pairing code never crosses the network. Both PCs prove they know it, so a machine that answers at a mistyped or spoofed address cannot pair with you; the pairing then fails with "That PC did not prove it showed this code. Check the address and try again." Both sides send a heartbeat every 20 seconds, and the status lines refresh on their own.

## With Claude sessions

**Teach Claude Code about Deskbar** installs the skill and hooks that make the bar flash when a session needs you and send a session's links and windows to its own workspace. **Claude Code sessions keep their tasks in the task list**, under it, adds the hooks that tie each session to a task, and **Resume the sessions of open tasks after a restart or a crash**, under that, wakes the session of an open task that is no longer running. **Only sessions started from Deskbar get a task**, also under the tasks box and off until you tick it, leaves out the sessions you start yourself in VS Code or a terminal. See [Claude Code sessions](claude-sessions.md) and [Tasks](tasks.md#settings).

## Related

- [The bar](the-bar.md) and [Docking and taskbar pieces](docking.md) explain the bar's settings.
- [Switching workspaces](switching.md) and [Quick find](quick-find.md) explain the shortcuts.
- [Updates](updates.md) explains the update check.
- The README on [installing and starting with Windows](../../README.md#install) and [Deskbar Pro](../../README.md#deskbar-pro).
