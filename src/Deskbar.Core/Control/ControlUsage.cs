namespace Deskbar.Core.Control;

// The one description of every remote-control command. `help` prints it, a command given the wrong
// arguments prints its own line from it, and the README points here rather than repeating it, so what
// the running app says it accepts and what it actually accepts cannot drift apart.
//
// Grouped the way the bar's menus are, because "expose all the commands that are available via context
// menu" (Petre) is the brief: each section names the menu it mirrors.
public static class ControlUsage
{
    public sealed record Command(string Verb, string Arguments, string Description);

    public sealed record Section(string Title, IReadOnlyList<Command> Commands);

    public static readonly IReadOnlyList<Section> Sections =
    [
        new("Listing", [
            new("workspaces", "", "every workspace as JSON: name, group, row, colour, folded, pinned, current"),
            new("windows", "", "every window as JSON: hwnd, title, originalTitle, process, workspace"),
            new("desktops", "", "every virtual desktop as JSON, including unnamed ones"),
            new("version", "", "the running build as JSON: version, exe, packaged"),
        ]),
        new("Quick find", [
            new("find", "[text...]",
                "open quick find, as its shortcut does, with the text already typed: every window, browser tab and\n"
                + "      VS Code tab on every workspace"),
        ]),
        new("Creating, and moving windows", [
            new("create", "<name> [placement] [--folder <path>]", "create a workspace; already existing is not an error; --folder sets its folder"),
            new("move", "<workspace> [--create [placement]] [--no-follow] (--title <text> | --hwnd <handle>)...",
                "move windows; every selector must match or nothing moves (exit 3). Moving the window you are\n"
                + "      in takes you along, as a drag does; --no-follow leaves you where you are"),
            new("start", "<workspace> [--create [placement]] [--cwd <folder>] -- <program> [arguments...]",
                "start a program and put its window in that workspace as it opens, without taking you along.\n"
                + "      Its windows for the next 30 s go there, and the first new window of the same exe (a browser or\n"
                + "      editor that hands the request to a copy already running). Deskbar starts nothing on its own"),
            new("open", "<link> [--from <folder>]",
                "open a link where the caller works: when the VS Code window whose folder holds --from (the caller's\n"
                + "      own folder if not given) is in a background workspace, a new default-browser window opens\n"
                + "      there, without taking you along; otherwise the link opens as usual. The reply says which"),
            new("attention", "[--from <folder>]",
                "ask for the user: the workspace of the VS Code window whose folder holds --from (the caller's own\n"
                + "      folder if not given) blinks on the bar and that window's icon glows, until the user goes there.\n"
                + "      Nothing happens when the user is already on that workspace"),
            new("claude-hook", "[--entry <value>] [--attended <value>] [--job <value>] [--from <folder>]",
                "what Claude Code's hooks run (claude-hook.cmd for Notification and Stop, claude-task-hook.cmd for\n"
                + "      SessionStart, UserPromptSubmit and SessionEnd), with the hook's JSON on stdin: Notification and\n"
                + "      Stop ask for the user as attention does, and Stop asks a session whose task is still in progress,\n"
                + "      with no background work, to run task ask when the next move is the user's (once per turn).\n"
                + "      A session whose question Deskbar set aside while it worked after the user's reply is asked\n"
                + "      instead to ask it again or run task answered (once per turn, background work or not).\n"
                + "      Prints only what the session should read, and exits 0\n"
                + "      even when Deskbar is not running; JSON that is not a hook's exits 1"),
            new("claude-wait", "[--entry <value>] [--attended <value>] [--job <value>] [--from <folder>]",
                "what claude-wait-hook.cmd runs once after each of a session's turns, with the hook's JSON on stdin:\n"
                + "      registers the session's comment waiter and prints the inbox file it watches, its gen file and\n"
                + "      its generation, one per line, so a comment you post on the session's task wakes it. Prints\n"
                + "      nothing for a headless session or with the task events off"),
            new("claude-hold", "--inbox <folder> [--held <session> <generation>] [the claude-wait options]",
                "what claude-hold-hook.cmd runs after each of a session's turns: registers as claude-wait (unless\n"
                + "      --held names one registered earlier), then waits in this process, asking Deskbar nothing more.\n"
                + "      Exits 10 with your comment on stderr, 11 with \"<session> <generation>\" once Deskbar has gone\n"
                + "      (run it again with --held when Deskbar is back), 0 otherwise. Never sent to Deskbar itself"),
            new("claude-mail", "[--entry <value>] [--attended <value>] [--job <value>] [--from <folder>] --claimed <name>",
                "what claude-mail-hook.cmd runs after a tool call once it has claimed the comment that arrived during\n"
                + "      the session's turn, with the hook's JSON on stdin: prints it as the hook's additionalContext, so\n"
                + "      a session at work reads it at its next step. Prints nothing for a subagent's tool call, a\n"
                + "      headless session, the manager, a keep-warm round or with the task events off; the script then\n"
                + "      puts the comment back for the next tool call or the end of the turn"),
            new("claude-retry", "[--entry <value>] [--attended <value>] [--job <value>] [--from <folder>]",
                "what claude-retry-hook.cmd runs before a tool call while the session has a call auto mode refused on\n"
                + "      record, with the hook's JSON on stdin: prints the PreToolUse answer \"ask\" when this call is the\n"
                + "      refused one, so it goes to your approval (the task's card or the terminal) instead of being\n"
                + "      refused again. Prints nothing for any other call"),
            new("claude-permission", "[--entry <value>] [--attended <value>] [--job <value>] [--from <folder>] --slot <req-n-n>",
                "what claude-permission-hook.cmd runs when Claude Code is about to ask for a permission, with the\n"
                + "      hook's JSON on stdin: puts the question on the background session's task page and prints the\n"
                + "      one-time code its answer will carry. Prints nothing when the question stays in the terminal\n"
                + "      (claude-permissions off, a session with no task, a dialog its card cannot draw).\n"
                + "      Only a click in Deskbar answers; no command does"),
        ]),
        new("Tasks", [
            new("task", "list [--closed|--waiting] [--brief]",
                "the open tasks in the bar's order (waiting on you, then done, then quadrants I to IV, each in its\n"
                + "      own order), as JSON: id, title, workspace, status, statusLine, waitsToStart (why its start or\n"
                + "      resume is queued, null when it is not), question, claudes, sessions, comments (a count),\n"
                + "      updatedAt, important, urgent, quadrant (I to IV) and order (its place in the quadrant, from 1;\n"
                + "      null while it waits on you or is done);\n"
                + "      --closed lists the closed ones instead, the latest closed first, to find one to reopen;\n"
                + "      --waiting lists only the tasks queued to start or resume, with the reason in waitsToStart;\n"
                + "      --brief (with or without --closed) prints one plain line per task instead: id, status, workspace,\n"
                + "      title, then its status line or the start of its description; the closed ones are the latest 300.\n"
                + "      The full JSON carries every thread, too much to look through for a duplicate"),
            new("task", "stats [--days <n>]",
                "the tasks panel's Stats as JSON: open now, added and finished in the last 7 days, the median hours\n"
                + "      to finish, and per local day (14 by default, today last) the open count at its end and the\n"
                + "      tasks added and finished (id, title, status); estimated is true while any finish time counted\n"
                + "      comes from before status changes were logged"),
            new("task", "cost <id>",
                "what one task's Claude sessions spent on it, as JSON: tokens (input, written to the cache, read from\n"
                + "      it, output), dollars at API list prices, calls, the largest context, the last call counted, and\n"
                + "      the split by model, by local day and by session; counted from the transcripts every five minutes\n"
                + "      and kept on the task, so it outlives them"),
            new("task", "costs [--csv]",
                "every task with a cost recorded, open and closed, costliest first, for analysis: the totals of cost\n"
                + "      per task as JSON, or with --csv one line per task (no thread, no split by model or day)"),
            new("task", "costs --window | --since <time>",
                "what each Claude session spent in the current five-hour limit window, or since a time (13:18 today,\n"
                + "      90m or 2h back, or 2026-12-06T13:18), as JSON: one row per session and task, costliest first,\n"
                + "      sessions on no task (the manager, your own) included, with the window's reading; from the calls\n"
                + "      Deskbar reads every 30 seconds, so a time before the window's start may be refused"),
            new("task", "overview", "one line per open task, for a quick look: id, status, flags, workspace, title, status line,\n"
                + "      question, whether a Claude is working, idle or done, and its pull requests with their state (open, merged,\n"
                + "      closed, unknown); subtasks indented, snoozed ones counted. It opens with two lines: the machine's load\n"
                + "      against the machine-busy thresholds, and the tasks that hold keeps back and how; from a project's\n"
                + "      assistant, its own project's tasks only"),
            new("task", "overview --project <name>", "the overview of one project's tasks only (those filed under its workspaces)"),
            new("task", "project-next <text>|- [--project <name>]",
                "a project's do-next list, drawn on its line at the top of the Inbox in place of the one Deskbar picks:\n"
                + "      short and ordered, e.g. \"Merge stock#792, then answer the WEB-583 question\"; - reads it from stdin,\n"
                + "      an empty text clears it. A project's assistant writes its own project's and gives no --project"),
            new("task", "show <id> [--all]",
                "one task in full, its thread included (the JSON of list, for one task). Of its ended sessions and\n"
                + "      status changes only the latest are printed, and sessionsLeftOut and statusLogLeftOut count the\n"
                + "      rest; --all prints every one"),
            // Deskbar-reports #37: what the manager could not see when a started session was not listed in time.
            new("task", "health [<id>]",
                "why a task's Claude sessions cannot be reached, as JSON: each session's state and why, its process ids,\n"
                + "      last activity and what Claude Code's list and its own job record say; starts Claude Code has not\n"
                + "      listed yet; starts a server refused; and the last start or resume that failed, with the reason.\n"
                + "      Without an id, only the open tasks that need a look. Reads only; changes nothing"),
            // The user's merge-commands skill reads this (ClaudeSkill.MergeCommandsText); it was a button on a project's
            // line until 2026-12-16.
            new("task", "merge-commands [--repo <owner/name>]",
                "the pull requests your tasks ask you to merge, with links, and the gh commands that merge them\n"
                + "      (Rebase and merge), as text; --repo keeps one repository's. While a main is red, the ones that\n"
                + "      do not fix it are listed as held, with no command; so are drafts and pull requests whose\n"
                + "      \"Tests passed\" is not green in AppifySheets/personalized-health. Prints them; merges nothing"),
            // Deskbar-reports #172: the Merge loop's script asks this before each merge.
            new("task", "red-main holds <owner/name>#<number> [--base <branch>]",
                "why that pull request should not merge now (its main is red and it does not fix it), as one line;\n"
                + "      an empty line when it may merge. --base is the branch it merges into: only the red one holds"),
            new("task", "add <title>|- [--workspace <name>|none] [--important] [--urgent] [--parent <id>] [--sort-out] [--on <where>] [--session <session>]",
                "add a note to the backlog (with --session, linked as related to that session's own task);\n"
                + "      --on pins where its sessions start, as task start --on does;\n"
                + "      without --workspace it goes on the workspace of the VS Code window\n"
                + "      whose folder holds the caller's own folder, else on the workspace of the\n"
                + "      latest task worked on in that folder's repo; - reads the title from stdin;\n"
                + "      the text's first line is the title and the lines below it the description (with --session\n"
                + "      the title is at most 80 characters, as task new's);\n"
                + "      --important and --urgent set its flags, and it goes to the top of the quadrant they give;\n"
                + "      --sort-out makes a free task flagged to be sorted out and starts its short sort-out session\n"
                + "      (it files the task into the right workspace and repo), and takes no --workspace, --parent or --session"),
            new("task", "close <id> [--stop-claude|--anyway]", "close a task: it leaves the bar and the window's open tasks; one Claude is still working on needs --stop-claude, which stops its background sessions; one that still asks something or has a live session, and whose work is not merged, needs --anyway"),
            new("task", "stop-claude <id>", "stop the turn Claude is on for a task, as Esc does in a terminal: its background sessions end the turn and stay idle with their conversation, and the task stays open"),
            new("task", "mode <id> manual|acceptEdits|plan|auto|bypass", "switch the permission mode of the task's running background session, as Shift+Tab does in its terminal (the mode menu under a task page's comment box); refused while a Deskbar terminal window is open on it or a question waits in it"),
            new("task", "model <id> opus|fable|sonnet|haiku", "put the task's running background session on the newest model of that family, this session only (the model menu under a task page's comment box); it reads its conversation again on the new model; refused while a Deskbar terminal window is open on it or a question waits in it"),
            // Deskbar-reports #32: a session line's End and the menus' "End all sessions (N)".
            new("task", "end-sessions <id> [<session>]", "end every session of the task that may still run, or the one named (full or short id), its Claude process included, windowless ones too, and mark it ended by you so nothing wakes it on its own; Open brings it back"),
            // Server-first placement PR 3b: the twin of the task menus' "Restart on" (the app's SessionMover).
            new("task", "restart <id> --on <machine|here> [--after-turn]",
                "restart the task's latest session on another machine, a paired server by its machine name or this PC:\n"
                + "      its work must be committed and pushed and Claude not in a turn, or it is refused with the reason;\n"
                + "      the session is ended where it runs, its transcript copied over and resumed there, so the\n"
                + "      conversation goes on; the task's sessions start there from now on (as start --on); the move's\n"
                + "      steps and outcome land in the task's thread; --after-turn waits for a turn under way to end\n"
                + "      instead of refusing, so a session can move itself: run it, then end your turn; run by the\n"
                + "      session it would move, the restart always waits like that, with or without --after-turn"),
            new("task", "reopen <id>", "reopen a closed task: in progress while a session is live on it, else backlog"),
            new("task", "status <id> <backlog|in-progress|waiting|done|others>",
                "set a task's status by hand (waiting is waiting on you; others is waiting on others, only for a task\n"
                + "      with an open GitHub thread with someone at its other end); close closes"),
            new("task", "rename <id> <title>|-", "rename a task; - reads the title from stdin; one line of at most 80 characters (a text with\n"
                + "      lines below its title is refused: the brief goes in with task describe <id> -)"),
            new("task", "move <id> <workspace>|none", "move a task to a workspace, or to none"),
            new("task", "comment <id> <markdown>|-", "add a comment to a task's thread, as you; - reads the markdown from stdin"),
            new("task", "delete <id>", "delete a task; the reply is the task as it was"),
            new("task", "flag <id> important|urgent on|off",
                "set or clear a flag, as the toggles on a line do; the task moves to the top of the quadrant it lands\n"
                + "      in (I urgent and important, II important, III urgent, IV neither)"),
            new("task", "order <id> top|end|<n>",
                "move a task within its quadrant, as a drag does: to the top, the end or place n counting from 1.\n"
                + "      A task waiting on you or done moves among the waiting or the done tasks, on top"),
            // Task 9 (docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md): the twins of a line's
            // double-click, "Start Claude on this" and the thread's Open (RemoteControl.Tasks.cs, TaskSessionCommands).
            new("task", "go <id>",
                "go to a task as a double-click on its line does: its workspace, then its Claude session's window (a\n"
                + "      background session's terminal is brought forward or opened, an ended one is resumed first)"),
            // Task dca4ebeb: the twin of the line menus' "Open in window" (TasksBoard.OpenWindow in the app).
            new("task", "open <id>",
                "open a task in a window of its own: the whole description, every comment, sessions and subtasks,\n"
                + "      editable; a task already open in one brings that window forward, onto the desktop in front"),
            // Task fdbc8832: the twin of the line menus' "Open in a new workspace" (TasksBoard.OpenInNewWorkspace in the app).
            new("task", "open <id> --new-workspace",
                "open a task's window in a new workspace right below the one in front, in its group (a group is made\n"
                + "      for that one when it has none), and go there; the workspace goes when the window closes, unless renamed"),
            // Deskbar task 683b662c: the twin of the line menu's "Own workspace" and the bar line's offer chip.
            new("task", "own-workspace <id>",
                "give a task its own workspace, right below the task's workspace and in its group, move the task's\n"
                + "      window, its sessions' VS Code windows and the windows they moved there, and go there; the windows\n"
                + "      go back and the workspace goes when the task closes"),
            // Deskbar task 05f05836: the "Start a Deskbar task" button on a GitHub issue or pull request.
            new("task", "new-from <github issue or pull request url>",
                "open the task that holds a GitHub issue or pull request, or make one from it, assigned to you, and open\n"
                + "      its window; nothing is started and nothing is written to GitHub (Start in the task claims and starts)"),
            // Task 5016d533: the twin of the line menus' "Copy link" (TaskLink).
            new("task", "link <id>",
                "a markdown link to the task for a pull request, an issue or a comment; clicked, it opens the task in\n"
                +"      Deskbar on a PC where Deskbar runs (https://deskbar.app/task#<id>, handed on to deskbar://)"),
            new("task", "start <id> [--folder <path>] [--model <model>] [--on <where>]",
                "start a background Claude session on the task, with the task as its first message; no window opens\n"
                + "      (task open-session or Open Claude shows it), and a failure goes to the task's thread, but a task\n"
                + "      you held is refused at once (use --anyway); without\n"
                + "      --folder it starts where exactly one folder is known and otherwise names them;\n"
                + "      --model names the model for this one session, otherwise it is the one claude-model holds;\n"
                + "      --on pins where this task's sessions start from now on, before the repo's remote run-on: a server's\n"
                + "      machine name or label (that server only, waiting while it has no room), here, or server; auto clears\n"
                + "      the pin. This PC's own machine name is here; a label this PC carries (remote labels) takes any\n"
                + "      machine with it, servers first and this PC as the overflow. Works with --anyway too"),
            // The twin of the line menus' "Sort it out" and "Sort it out again" (sort-out session design, final review I3).
            new("task", "sort-out <id>",
                "start the short sort-out session on a task on no workspace: it asks you through the task where it\n"
                + "      belongs, then hands it off to a fresh session in the right workspace and repo; refused for a task on\n"
                + "      a workspace, a finished one, or one an ordinary Claude session is working on"),
            // Task baf83d68: the twins of a line menu's Start anyway and Hold (ClaudeSessions.Hold.cs).
            new("task", "start <id> --anyway [--folder <path>]",
                "start or resume the task now, past the usage pace, the 85% reserve, the usage alarm's hold and a hold\n"
                + "      of your own, as your own click does: a start waiting for a slot goes at once, a held or waiting\n"
                + "      session is asked to look at its task again and carry on, a task with no session gets a new one\n"
                + "      (in --folder, or where exactly one folder is known); a plain start on a held task is refused;\n"
                + "      the reply's \"outcome\" says what went: a new session, the waiting start, already working, or\n"
                + "      asked to carry on with how many are ahead of it (sessions come up one at a time)"),
            new("task", "hold <id>",
                "stop the task's Claude session and hold it, as the 85% stop holds one: its turn ends at once, the\n"
                + "      session is kept warm, and nothing of Deskbar's wakes it until start --anyway or your comment;\n"
                + "      its status line says since when"),
            // Task baf83d68, Petre's pick "a" on 2026-12-01: a hold that lifts by itself once the limits are back.
            new("task", "hold <id> --until-limits",
                "the same stop, held only until the usage limits are back: once usage is out of the reserve and the\n"
                + "      pace has a slot, the session is told to carry on; refused while nothing limits Deskbar's own work"),
            new("task", "open-session <id> <session>",
                "open one of the task's sessions (its full id or short id) as its thread's Open button does"),
            new("task", "compact-session <id> <session>",
                "compact one of the task's sessions, as /compact does: an idle background one is stopped, compacted and\n"
                + "      resumed idle, an ended one is compacted and stays ended; refused while Claude works in it"),
            new("task", "clear-session <id> <session>",
                "clear one of the task's sessions, as /clear does: it is stopped if it runs in the background, and a fresh\n"
                + "      session starts on the task in its folder; the old one stays in the list"),
            new("task", "remote-control <id> [session]",
                "turn on Remote Control in one of the task's running sessions (its full or short id; the latest live one\n"
                + "      if none is named), as the Phone button in the task window does, to carry on from the Claude app;\n"
                + "      the session's claude.ai link lands in the task's thread; the user's command (and the manager's):\n"
                + "      refused when any other Claude session calls it"),
            // The manager session (docs/superpowers/specs/2026-11-25-manager-session-design.md, "The button").
            new("task", "manager",
                "open today's manager session, a Claude that coordinates your task board, as the bar's Manager button\n"
                + "      does: its window is brought forward, an ended one is resumed, and a new day clears it and starts afresh"),
            new("task", "manager compact",
                "compact today's manager session, as /compact does and the manager page's Compact button"),
            new("task", "manager clear",
                "clear today's manager, as /clear does and the manager page's Clear button: the same session is\n"
                + "      cleared, or replaced when it cannot be, and reads the board afresh"),
            // Task 9a61011a: the task inspector on demand, the manager page's Inspect button.
            new("task", "manager inspect",
                "look over every open task for what is wrong (a message held for a slot, a session stuck in a turn, merged\n"
                + "      work left unfinished, a red main nobody fixes) and wake today's manager with the findings to act on,\n"
                + "      as the manager page's Inspect button does; the timed sweep carries the same findings"),
            // Deskbar task 1aae707f: the assistant page's Undock and Dock.
            new("task", "manager undock [project]",
                "move a project's assistant out of the docked panel into a window of its own, as the page's Undock button\n"
                + "      does, so several can be open at once; with no project named, the one the panel shows"),
            new("task", "manager dock [project]",
                "put an undocked assistant back in the docked panel, as its window's Dock button does; the project's name\n"
                + "      is needed only when several are undocked"),
            // A Claude Code session's own forms (RemoteControl.ClaudeHook.cs). --session is the session's id, which the
            // hooks' briefing hands it; every form but join, new and later acts on that session's own task. `-` in a
            // text's place reads the text from stdin (ControlArguments.WithTextInput): free text on cmd's command line
            // is not safe, since deskbar.cmd hands it to cmd, which runs what follows a quote it misreads.
            new("task", "join <id> --session <session>",
                "a Claude session takes up a task (one of your notes becomes its work, in progress); the reply is the\n"
                + "      task, with the text of its thread's unsettled comments (task show prints the whole thread). A task\n"
                + "      another live session already holds is not joined: the user's words from this session go to that\n"
                + "      session as a comment, and the reply says to stand down"),
            new("task", "new <title>|- --session <session>",
                "a Claude session creates its task, on the workspace of the VS Code window showing its folder, or on none.\n"
                + "      Refused for a session already on an open task (task later or task subtask for more work) and for a\n"
                + "      title that is one of Deskbar's own messages (join the task it names instead). The text's first line is\n"
                + "      the title, a few words of at most 80 characters (a longer one is refused); the brief goes below a\n"
                + "      blank line and becomes the description. later and subtask take their text the same way"),
            new("task", "status-line <text>|- --session <session>", "the short line a session keeps current on its task"),
            new("task", "brief <markdown>|- --session <session>", "replace your task's context and decisions, shown in its\n      GitHub issue; at most 4,000 characters"),
            new("task", "ask <question>|- --session <session>",
                "the session's task waits on you with the question, and its workspace blinks as attention does. With -,\n"
                + "      the text may end in a line `--options` and then up to 4 answers, one per line (each at most 40\n"
                + "      characters, all different), which become buttons under the question; on stdin, never on the command line"),
            // Task a87891ca: a deploy hand-over is asked like a question and drawn as merged, waiting for the user's deploy.
            new("task", "ask <text>|- --deploy --session <session>",
                "a deploy hand-over, not a question: the change is merged and built and only your deploy is left. The task\n"
                + "      waits on you drawn as the merged ring (\"Merged. Waits for your deploy\"); task deployed settles it"),
            // Deskbar task bcbd8533: words typed in the terminal about something else set the question aside too.
            new("task", "ask --again --session <session>",
                "the question Deskbar set aside while the session worked after your message goes back word for word, in\n"
                + "      its old place, when that message was about something else"),
            new("task", "answered --session <session>",
                "the session's question is settled: its task goes back to in progress and the blink stops. A prompt\n"
                + "      never settles it; the session runs this"),
            new("task", "ask <question>|- [--task <id>]   (the manager session, from its folder)",
                "the manager's own question: one violet line above every task's question; a new one replaces it.\n"
                + "      --task names the task it sends you to: your answer there, or its close, clears the line too"),
            new("task", "answered   (the manager session, from its folder)",
                "the manager's question is settled and its line goes; the user's reply to the manager clears it too"),
            new("task", "done --session <session>", "a session marks its own task done; only you close it"),
            // Deskbar-reports #137 (TaskStatus.WaitingOnOthers).
            new("task", "waiting <text>|- --session <session>",
                "a session's own side is finished and a colleague has the next move on a GitHub thread with someone at its\n"
                + "      other end: the task waits on others, out of view, with the text (what they have to do) as its status\n"
                + "      line; their comment brings it back to in progress and wakes the session, as does a pull request\n"
                + "      marked ready, asking for your review or getting new commits (Deskbar-reports #143); the thread\n"
                + "      closing makes it done. Refused with no such open thread, or while the task asks you something;\n"
                + "      - reads stdin. To put a task aside until a colleague moves, use this, not a timed snooze\n"
                + "      (your own pull request that a colleague merges has no such thread: snooze that one)"),
            new("task", "hand-off <workspace> --folder <path> --session <session>", "a sort-out session files its task in a workspace and starts its session in that folder"),
            new("task", "comment <markdown>|- --session <session>", "a comment on the session's own task, signed by the session"),
            new("task", "later <title>|- [--on <where>] --session <session>",
                "a backlog note on the caller's workspace, a follow-up for later, linked as related to the session's\n"
                + "      own task so it says where it came from; Deskbar starts a session on it once that task is no longer\n"
                + "      worked on. --on pins where its sessions start, as task start --on does: a task that needs one PC\n"
                + "      (a tool or access only it has) names that PC or a label it carries, here being the PC that keeps\n"
                + "      the task list. In every form that takes text, -\n"
                + "      reads the text from stdin (a heredoc in Git Bash): free text never goes on the command line"),
            new("task", "subtask <title>|- [--no-start] [--model <model>] [--on <where>] --session <session>",
                "a Claude session splits its work: a subtask of its own task, assigned to Claude, and a background\n"
                + "      session starts on it at once in the caller's repo, with no window (--model picks its model;\n"
                + "      --on pins where its sessions start, as task start --on does, before the first one);\n"
                + "      --no-start leaves it in the backlog for a start by hand, and Deskbar's pickup leaves it too.\n"
                + "      When its own task is already a\n"
                + "      subtask, a sibling under the same parent, linked as related to the task it was split from.\n"
                + "      Under a batch (task batch) none starts: you build it"),
            // Deskbar task efab8102: a batch's own session builds its subtasks (TaskItem.Batch).
            new("task", "batch [--off] --session <session>",
                "make the session's own task a batch: its subtasks (gathered with task parent <id> <your task>, or added\n"
                + "      with task subtask) get no session of their own. Their sessions hand over to you and stop, nothing\n"
                + "      starts, resumes or wakes one, the user's comments on them come to you, and your task done finishes\n"
                + "      them. Build them all in your one pull request; --off makes it a plain parent again"),
            new("task", "pr <url> --session <session>",
                "a pull request the session opened, on its own task, so the tasks panel's search finds the task by its\n"
                + "      number. A `gh pr create` is recorded by itself; this is for one opened another way. - in the url's\n"
                + "      place reads it from stdin, for a shell whose guard refuses a command line that names GitHub"),
            // Task 1565789d: a deploy pull request, one the session did not open, watched for its merge (TaskItem.DeployPullRequests).
            new("task", "pr <url> --deploy --session <session>",
                "a pull request you ask the user to merge but did not open (a release's pull request in a stacks\n"
                + "      repository), as the deploy step of your own task: Deskbar tells you once when it is merged or\n"
                + "      closed, and its merge settles no question, since the deploy still follows"),
            // Deskbar-reports #59: a pull request recorded by mistake comes off again, so the watch stops asking about it.
            new("task", "pr <url> --remove --session <session>",
                "take a pull request off your own task, one recorded by mistake (someone else's you only noted\n"
                + "      as a reference): Deskbar stops watching it for this task"),
            // Task 4c1efc97: a picked-up issue, watched for the other side's comments (TaskItem.Issues, IssueWatchPoll).
            // Task cee0092e: --filed, for one the session filed that the hook did not record.
            // PR comment watch: a pull request link goes on as asked (a thread the session asked on some other way than its
            // own `gh pr comment`, which the hook records by itself).
            new("task", "issue <url> [--filed] --session <session>",
                "an issue or a pull request, on the session's own task: a GitHub issue the session picked up (another\n"
                + "      side filed it), or a pull request it asked a question on. Deskbar asks gh about it every minute,\n"
                + "      writes the other side's new comments onto the task and wakes the session, so it needs no polling\n"
                + "      loop. A `gh issue create` is recorded by itself, as the side that filed it, and a `gh pr comment`\n"
                + "      as asked; --filed adds an issue the session filed that was not recorded (filed earlier or another\n"
                + "      way), and the other side's comments already on it reach the session as news. To ask a colleague's\n"
                + "      Claude: `gh pr edit --add-assignee <login> --add-label claude` then `gh pr comment` ending with the line\n"
                + "      <!-- deskbar:asker -->; or `gh issue create --assignee <login> --label claude`, body ending with the line\n"
                + "      <!-- deskbar:business -->"),
            // Task 8470d176, phase 2: a session reports the deploy it checked (RunningChanges, TaskBoard.MarkDeployed).
            new("task", "deployed <note>|- --session <session>",
                "the session's own task's change runs where its app is deployed: the note is the evidence (the version\n"
                + "      seen in the app's logs, health page or deploy output). Until then a done task with a pull request\n"
                + "      outside Deskbar's own repository shows a hollow ring; Deskbar checks its own repository by itself"),
            // Task 485ba96b: the session cannot see where its change runs, and says why (TaskBoard.MarkDeployUnknown).
            new("task", "deployed <reason>|- --unknown --session <session>",
                "the session cannot tell whether its own task's change was deployed: the reason says what it has no\n"
                + "      access to (the server's logs, its health page). The task shows \"Can't check the deploy\" with the\n"
                + "      reason instead of a question, and you may finish with task done; a later deploy report replaces it"),
            // Deskbar task 30a1e404: a session hands its deploy check to Deskbar (DeployRecipes, DeployRecipeWatch).
            new("task", "deploy-check -|<url>... [--repo owner/name] [--commit <sha>] --session <session>",
                "hand the deploy check of the session's own task to Deskbar, then stop: each page must show the commit\n"
                + "      the deployed app runs (a version page, a health page's JSON). Give the pages on stdin with -, one per\n"
                + "      line (a URL with & breaks on the command line). This client reads each page first, refuses one with\n"
                + "      no commit, and its reply says which commit it read (deployCheckRead). Deskbar then checks every 5\n"
                + "      minutes whether that commit holds the task's merged pull requests, reports the deploy and marks the\n"
                + "      task done, waking no session. Pull requests reported deployed before the hand-over do not count:\n"
                + "      for a deploy pull request that pins a build, name the build's commit with --commit <sha>, and the\n"
                + "      page must hold it too (refused when there is nothing left to wait for)"),
            new("task", "family --session <session>",
                "the parent, the siblings, the linked tasks and their sessions (with transcript files) of the session's own\n"
                + "      task, as the task join reply gives them; read it again when they may have moved on"),
            // Task links (docs/superpowers/specs/2026-11-25-task-links-design.md): a session links its own task.
            new("task", "duplicate-of <id> --session <session>",
                "the session's own task is the same work as task <id>: it closes as that task's duplicate, which the\n"
                + "      tasks panel shows as Duplicate; reopening it drops the link"),
            new("task", "relate <id> --session <session>",
                "link the session's own task to task <id> as related; both show the link, and a session joining either reads it"),
            new("task", "unrelate <id> --session <session>", "remove the related link between the session's own task and task <id>"),
            new("task", "fixes <id> --session <session>",
                "the session's own work fixes task <id> too: both pages show the link, and task <id> closes when this task\n"
                + "      is reported deployed (unless it still has work of its own)"),
            new("task", "fixed-by <id> --session <session>",
                "the session's own task was fixed by task <id>'s work: the same link, made from the fixed side"),
            // Deskbar-reports #135: a red run that carried several merges, and this session's merge broke it.
            new("task", "red-main take [--repo owner/name] --session <session>",
                "the session's own merge broke main: its task takes main's fix from the task Deskbar named, which is\n"
                + "      told to leave it. --repo picks the repository when main is red in more than one of the task's"),
            // Deskbar-reports #139: a red run with more than one cause, and this session's merge broke a part of it.
            new("task", "red-main share [--repo owner/name] [--pr <number>[,<number>]] --session <session>",
                "the session's own merge broke a part of what fails on main: its task fixes that part alongside the\n"
                + "      task that owns the fix, which keeps the rest. --repo as for take. Run by the task that owns the fix\n"
                + "      (Deskbar-reports #171), it asks the tasks whose merges are on main to fix what they broke; --pr asks\n"
                + "      only the tasks of the pull requests named"),
            new("task", "comment-settle <comment-id> --session <session>",
                "settle one of the session's own comments: it stays but folds away in the tasks window. task answered\n"
                + "      settles the session's comments written since its question was asked; another session's is refused"),
            new("tasks-window", "show|hide|inbox|list|matrix|stats",
                "open the tasks panel beside the bar, as the bar's \"All tasks\" does (every task grouped as on the bar,\n"
                + "      the closed ones under their filter, each with its comments), or close it; inbox, list or matrix switches its\n"
                + "      view (the Inbox's three tabs, Needs you, Claude and Notes; or Covey's 2 by 2: urgent and not urgent across,\n"
                + "      important and not important down), remembered;\n"
                + "      stats opens it on its Stats view (added, finished and open tasks per day, each task a link), not remembered"),
            new("tasks-window", "sort own|longest|recent|costliest|cheapest",
                "order the panel's lines inside each group and caption, as the List's Cost and Age headers and the Inbox's\n"
                + "      Sort menu do: longest or recent by the time a line shows (the List's age, the Inbox line's time in its\n"
                + "      state), costliest or cheapest by what the task's sessions spent; own is your order. Remembered, one sort\n"
                + "      for the List and the Inbox; dragging a line is off while sorted"),
            new("task", "assign <id> me|claude",
                "hand a task to yourself or to Claude, as the tasks window's \"Assign to\" menu does. The bar lists only the tasks\n"
                + "      assigned to you; a note assigned to Claude is offered to a new session on its workspace"),
            new("task", "describe <id> <markdown>|-",
                "set your own description under a task's title, as Edit in the tasks window does; empty clears it. - reads the\n"
                + "      markdown from stdin. A Claude task's status line is the session's and stays as it is"),
            new("task", "comment-edit <comment-id> <markdown>|-",
                "rewrite one of your own comments (ids are in task list's thread); a comment a session wrote is refused"),
            new("task", "parent <id> <parent-id>|none",
                "make a task a subtask of another, or a plain task again (none). One level: a subtask cannot have\n"
                + "      subtasks, and a task with subtasks cannot become one. Under a batch its sessions hand over to the batch's (task batch)"),
            new("task", "batch <id> [--off]",
                "make a task a batch: its own session builds its subtasks, which hand their sessions over to it and get\n"
                + "      none of their own; --off makes it a plain parent again. A subtask cannot be one"),
            new("task", "family <id>",
                "what a Claude session on the task reads about the tasks around it: the parent, the siblings or its\n"
                + "      subtasks, the tasks it duplicates or is related to, and their sessions with transcript files; plain text"),
            new("task", "duplicate <id> <of-id>",
                "close a task as a duplicate of another, as the tasks panel's \"Duplicate of...\" does; a duplicate of a\n"
                + "      duplicate names the original. The rules of close hold (task close)"),
            new("task", "relate <id> <other-id>", "link two tasks as related, as the tasks panel's \"Related to...\" does"),
            new("task", "unrelate <id> <other-id>", "remove the related link between two tasks"),
            new("task", "fixed-by <id> <by-id>", "record that task <by-id>'s work fixes task <id>, as the tasks panel's \"Fixed by...\" does"),
            new("task", "unfix <id>", "remove the fixed-by link from a task"),
            new("task", "goal <id> <goal-id>|none",
                "count a task toward an open goal of any period, as the tasks window's \"...\" menu \"Goal\" does, or toward none"),
            new("task", "snooze <id> 1h|3h|tomorrow|monday|<n>m|<n>h|<n>d",
                "hide a task from the bar and the tasks panel for a while, as a line's snooze button does: an hour, three\n"
                + "      hours, until 09:00 tomorrow or next Monday, or any length in minutes, hours or days. It comes back by\n"
                + "      itself, or sooner when a session asks or finishes or its status changes; task list shows snoozedUntil"),
            new("task", "wake <id>",
                "bring a snoozed task back now, as \"Wake now\" does"),
            new("task", "pin <id>",
                "pin a task to the top of the Inbox, as a line's \"Pin to top\" does: its line shows above the lines of\n"
                + "      every tab until unpinned; task list shows pinnedOnTop"),
            new("task", "unpin <id>",
                "take a task's pin off, as \"Unpin\" does: its line goes back to its own tab and section"),
            // Priority tasks (Deskbar task 861bbb5a, TaskItem.Priority): the twin of the page's "Priority" checkbox.
            new("task", "priority <id> on|off",
                "make a task a priority task, or an ordinary one again, as its page's \"Priority\" checkbox does: its\n"
                + "      session starts, resumes and wakes past the start queue, the machine-busy hold and the usage\n"
                + "      reserve, up to 95% of either usage window; your hold, Claude's own limit and a lost login still\n"
                + "      stop it. A session sets it only when you tell it to; task list shows priority"),
            // Evergreen tasks (Deskbar task 8e5b3ab2, TaskItem.Evergreen): the twin of the page's "Evergreen" checkbox.
            new("task", "evergreen <id> on|off",
                "make a task evergreen, or an ordinary one again, as its page's \"Evergreen\" checkbox does: an\n"
                + "      evergreen task is never done (task done and close-when-finished are refused, a Done one goes back\n"
                + "      in progress) and is closed only from its menu. For a standing task the user keeps sending work to,\n"
                + "      like a round; task list shows evergreen"),
            // Recurring tasks (docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, task 0b78269e).
            new("task", "repeat <id> <schedule>|off [--model <model>] [--folder <path>]",
                "make a task recurring: a background Claude session starts on it at each time, in a folder (the task's\n"
                + "      only known one, or --folder; a worktree is kept as its repo) on a model (Sonnet unless --model). A\n"
                + "      schedule is every <n>m or every <n>h (15 minutes to 24 hours, optionally then a window such as\n"
                + "      09:00-19:00), daily HH:MM, weekdays HH:MM or weekly <day> HH:MM, in this machine's time. A time\n"
                + "      that comes while the last run still works is skipped, with an alert; a finished, idle or silent one is\n"
                + "      ended so the new run starts, and an open question holds nothing back. off ends it. A session\n"
                + "      sets its own with task repeat <schedule>|off [--model <model>] [--folder <path>] --session <id>\n"
                + "      (the folder defaults to its repo); task list shows repeat and nextRun"),
            // Task 3dd07539: the twin of a line's Reevaluate button and menu item (TaskService.Reevaluate).
            new("task", "reevaluate <id>",
                "ask the task's Claude session to check where the task really stands and fix what is stale: settle a\n"
                + "      question already answered, mark finished work done, rewrite an old status line. It reaches an idle\n"
                + "      or ended session as a comment does; a task no session worked on is refused"),
            new("task", "pr <id> <url>", "put a GitHub pull request on a task, so the tasks panel's search finds the task by its number"),
            new("task", "pr <id> <url> --deploy", "put a deploy pull request on a task: its Claude session is told once when it is merged or closed"),
            new("task", "pr <id> <url> --remove", "take a pull request off a task, from its own or its deploy pull requests"),
            // PR comment watch: a pull request link goes on as asked (RemoteControl.ThreadSide).
            new("task", "issue <id> <url> [--filed]", "put a GitHub issue someone else filed, or a pull request the task asked on, on a task: Deskbar watches\n"
                + "      it and wakes the task's session on the other side's comments.\n"
                + "      --filed: the task's own side filed the issue (before Deskbar recorded `gh issue create`); comments already on it count as news"),
            new("task", "deployed <id> <note>|-",
                "record that a task's change runs where its app is deployed, as \"Mark deployed\" on a line's menu does;\n"
                + "      the note says how you know. Needs a pull request recorded on the task (task pr)"),
            new("task", "deployed <id> <reason>|- --unknown",
                "record that a task's session cannot tell whether its change was deployed, and why"),
            new("task", "deploy-check <id> -|<url>... [--repo owner/name] [--commit <sha>]",
                "hand a task's deploy check to Deskbar: it reads each page's commit every 5 minutes and reports the\n"
                + "      deploy once the commit holds the task's merged pull requests (the session's form, by the task's id)"),
        ]),
        // the project line in the Inbox (a project is a bar group) (RemoteControl.Projects.cs, Tasks/TaskProjects.cs).
        new("Projects", [
            new("project", "list",
                "every project as JSON: name, its workspaces, whether it is open in the Inbox, snoozedUntil, weekends.\n"
                + "      A project is a group on the bar, named as the group: group workspaces on the bar to make one"),
            new("project", "open <name>", "show a project's tasks under its line in the Inbox (a click on the line)"),
            new("project", "fold <name>", "fold a project's tasks behind its line again"),
            new("project", "merge-commands <name>",
                "the project's pull requests waiting on your merge, with links, and the gh commands that merge them.\n"
                + "      A pull request is its own task's project's, whichever task asks for the merge.\n"
                + "      Prints them; merges nothing (task merge-commands gives one repository's)"),
            new("project", "merge-loop <name>",
                "the loop the Merge loop button on the project's line posts on its assistant's page: every open pull\n"
                + "      request that is not a draft, in the repositories the project owns (those its tasks have the most pull\n"
                + "      requests in), merged one at a time with Rebase and merge; while a main is red it holds the ones that do\n"
                + "      not fix it, and in AppifySheets/personalized-health any whose \"Tests passed\" is not green. Prints it;\n"
                + "      merges nothing"),
            new("project", "snooze <name> <when>|--weekends on|off|--wake",
                "snooze a project with every open task under it, as its line's Snooze menu: until <when> (1h, 3h,\n"
                + "      tomorrow, monday, or a time); --weekends on puts it to sleep every Saturday 00:00 to Monday 09:00;\n"
                + "      --wake wakes it now (for the rest of the weekend, when the switch put it to sleep). Its tasks stay\n"
                + "      hidden until it wakes, even when a session asks something. Quote a <when> with a space in it"),
        ]),
        new("Goals", [
            new("goal", "list [--week [<date>] | --month [<date>] | --all]",
                "this month's then this week's goals as JSON: id, title, kind (week or month), period (its first day),\n"
                + "      status (open, done or dropped), order, parent, progress (\"3 of 5 done\") with tasksDone, tasks,\n"
                + "      weeksDone and weeks (null on a weekly goal), and taskIds; --week or --month with a yyyy-MM-dd date\n"
                + "      lists the period holding it, bare the current one; --all every goal, the oldest period first"),
            new("goal", "add <title>|- [--week [<date>] | --month [<date>]]",
                "add a goal at the end of a period: this week without an option, the current month with a bare\n"
                + "      --month, the week or month holding a yyyy-MM-dd date otherwise; - reads the title from stdin"),
            new("goal", "done <id>", "mark a goal done (your call: finishing its tasks never does)"),
            new("goal", "drop <id>", "drop a goal that did not happen; it stays in its period, as dropped"),
            new("goal", "reopen <id>", "open a done or dropped goal again"),
            new("goal", "rename <id> <title>|-", "rename a goal; - reads the title from stdin"),
            new("goal", "delete <id>",
                "delete a goal made by mistake; its tasks and weekly goals are freed; the reply is the goal as it was"),
            new("goal", "carry <id> [--week [<date>] | --month [<date>]]",
                "move a goal, its tasks still attached, to another period of its kind; without an option to the\n"
                + "      current week or month"),
            new("goal", "parent <id> <monthly-id>|none",
                "set the monthly goal a weekly goal serves, one of a month its week touches, or none"),
            new("goal", "prompt [dismiss]",
                "whether a weekly or monthly review is due, as JSON {due: week, month or null}; dismiss marks this\n"
                + "      week and month as reviewed"),
        ]),
        new("Workspace row menu", [
            new("rename", "<workspace> <new name>", "Rename…"),
            new("reorder", "<workspace> up|down|top|end|<n>", "Move up / down / to top / to end, or to position n among its peers"),
            new("fold", "<workspace>", "Fold row (the name line only, no icons, except while you are on it)"),
            new("unfold", "<workspace>", "Unfold row"),
            new("pin-workspace", "<workspace>", "Pin to strip: an item on every strip, the bar and the taskbar that goes in, and back out"),
            new("unpin-workspace", "<workspace>", "Unpin from strip"),
            new("jump", "<workspace>", "Go to a workspace, or back where you came from if you are on it"),
            new("tile", "<workspace>", "Tile windows: a grid per screen, kept tidy as windows come and go"),
            new("untile", "<workspace>", "Stop tiling; windows stay where they are"),
            new("tile-jump", "left|right|up|down",
                "Go to the tile beside the active one on the workspace in front, as the tile shortcuts do; JSON {hwnd}, null\n"
                + "      when nothing lies that way"),
            new("even", "<workspace>", "Even out tiles: equal splits, your shape kept"),
            new("reset-grid", "<workspace>", "Back to the automatic grid"),
            new("keep-space", "<workspace> on|off", "Always keep the space when a tiled window closes, for the next window; off keeps it only on screens resized by hand"),
            new("color", "<workspace> <colour>", "Colour (a grouped workspace sets its group's colour)"),
            new("delete", "<workspace> [--close-windows]", "Delete workspace…; refuses while windows are open unless --close-windows"),
            new("switch", "<workspace>", "go to that workspace, as clicking its row does"),
            new("folder", "<workspace>", "the Folder submenu as JSON: the folder its tasks start Claude in, the folders offered, the hidden ones"),
            new("folder", "<workspace> <path>",
                "Folder > Always start here: new tasks there start Claude in <path> (absolute, existing), trusted for\n"
                + "      Claude Code"),
            new("folder", "<workspace> none", "Folder > Clear folder"),
            new("folder", "<workspace> hide <path>", "Folder > Don't offer this: <path> leaves the folders offered"),
            new("folder", "<workspace> show-hidden", "Folder > Offer hidden folders again"),
        ]),
        new("Bookmark chip menu", [
            new("bookmark", "list [<workspace>]",
                "every bookmark as JSON (or one workspace's): workspace, id, name, kind, target, arguments, workingDirectory,\n"
                + "      screen (the screen it opens on, or null), color (#RRGGBB or null), running (a running program or app shows no chip; a link\n"
                + "      runs while the browser window it went into stays open, and its chip is drawn bright)"),
            new("bookmark", "add <workspace> --url <url> | --program <path> [--cwd <folder>] [-- <args>] | --app <id> [--name <name>]",
                "add a bookmark chip to the workspace's row: --url is the twin of the row menu's \"Bookmark link from\n"
                + "      clipboard\" and of dropping a link on the row; --program and --app are the twins of a drop and of\n"
                + "      a window's \"Bookmark this\". A name that is not given comes from the target; a duplicate is refused"),
            new("bookmark", "rename <workspace> <name|id> --name <name>", "Rename…"),
            new("bookmark", "remove <workspace> <name|id>", "Remove"),
            new("bookmark", "open <workspace> <name|id>", "Open: switch to the workspace and start the bookmark"),
            new("bookmark", "open-all <workspace>", "Open all bookmarks: every chip showing, in order, one switch"),
            new("bookmark", "move <workspace> <name|id> [--to <workspace>] [--screen <n> | --any-screen]",
                "dragging a chip: --to moves it to another workspace's row (refused when that workspace has the same\n"
                + "      bookmark), --screen makes a program or app open on screen n and sit in that screen's lane,\n"
                + "      --any-screen forgets the screen. A link has no screen"),
            new("bookmark", "color <workspace> <name|id> <#RRGGBB|default>",
                "Colour: the chip's outline and the bar under it (a palette name works too; the icon itself never changes)"),
        ]),
        new("Group menu", [
            new("group-create", "<group name> <first workspace>", "New group…"),
            new("group-join", "<workspace> <group>", "Move into group (joins at the bottom)"),
            new("group-leave", "<workspace>", "Move out of group"),
            new("group-rename", "<group> <new name>", "Rename group…"),
            new("group-color", "<group> <colour>", "the group's colour"),
            new("group-fold", "<group>", "Fold group (one line: the group's name and its members' names)"),
            new("group-unfold", "<group>", "Unfold group (each member as it was)"),
            new("group-reorder", "<group> up|down|top|end|<n>", "Move group up / down / to top / to end, or to row n of the bar"),
            new("ungroup", "<group>", "Ungroup (members keep their places)"),
        ]),
        new("Unnamed desktop menu", [
            new("name-desktop", "<desktop id or number from desktops> <name>", "Name this desktop…"),
        ]),
        new("Window icon menu", [
            new("rename-window", "<hwnd> <short name>", "Rename this window…"),
            new("rename-app", "<hwnd> <short name>", "Rename all <app> windows… (refused for a Store app's shared frame)"),
            new("rename-pattern", "<title pattern> <short name>", "Rename by title pattern… (* is a wildcard)"),
            new("name-by-folder", "<hwnd> on|off", "Name <app> windows by folder"),
            new("remember-workspace", "<hwnd> on|off",
                "Remember <app>'s workspace (on: the app's windows open in the workspace this window is in, and\n"
                + "follow it when you move one; off: they open where they are opened)"),
            new("restore-title", "<hwnd>", "Restore title"),
            new("break-out", "<hwnd>",
                "Break out to a new workspace (makes a workspace right below the one in front, named after the window,\n"
                + "      moves the window there and switches to it)"),
            new("pin-tile", "<hwnd> on|off",
                "Pin here / Unpin: a pinned tile keeps its exact place and size, and the other tiles of its screen are\n"
                + "      laid out around it"),
            new("lock-tile", "<hwnd> on|off", "The old name of pin-tile, kept so scripts written for it still work"),
            new("float", "<hwnd> on|off", "Float this window: out of tiling until it closes or is dragged back in (on), or tiled again (off)"),
            new("split-last", "<hwnd> on|off",
                "Split <app> windows last: a new window never lands in the column of the app's three latest windows"),
            new("pin", "<hwnd>", "show the window on every workspace, as dropping it on the pin row does"),
            new("unpin", "<hwnd>", "undo pin"),
            new("close-window", "<hwnd>", "Close (asks the window to close, as its X does)"),
            new("force-close", "<hwnd>", "Force close (ends the process that owns the window; for a Store app, the app inside its shared frame)"),
            new("close-all", "<hwnd>", "Close all <app> processes (ends every process running the window's exe; for a Store app, the app inside its frame)"),
            new("restart-app", "<hwnd>",
                "Restart all <app> windows (ends every process running the window's exe, waits for them to go, and\n"
                + "      starts the exe again bare; VS Code and a browser then restore their own windows, and the folder\n"
                + "      each editor window has open puts it back in the workspace it was in)"),
        ]),
        new("Screen strip menu", [
            new("keep-clear", "[<screen> on|off | <screen> allow|disallow <app>]",
                "Keep new windows off this screen (a new window that opens there moves to another screen, unless its\n"
                + "      app is allowed there; a window you drag or drop there allows its app). With no arguments, lists\n"
                + "      every screen, whether it is kept clear and its allowed apps; allow|disallow edits that list"),
            new("break-out-screen", "<screen>",
                "The strip's break-out button: every window of the workspace in front on that screen goes to a new\n"
                + "      workspace right below it, named after the window in front there, and you go with them; the other\n"
                + "      screens are empty in it. <screen> is the number keep-clear lists"),
        ]),
        new("Bar", [
            new("bar", "minimize|restore|dock|undock|across|edge",
                "Minimize bar, or bring it back; turn the Dock to screen edge setting on or off; dock across the line between two screens, or back to one screen's edge"),
            new("stats", "detach|attach",
                "Detach stats into a window (the CPU, memory, disk and GPU line in a small always-on-top window), or Put stats back on the bar"),
            new("arrange", "on|off",
                "Arrange workspaces (drag rows on the bar) / Done arranging"),
            new("window-lines", "split|whole",
                "Right third of window lines switches workspace, or Whole window lines bring the window up"),
            new("window-list", "row|bottom|screens",
                "Where the current workspace's titled window list goes: in its row on the bar, at the bottom of the bar, or in a strip along the top of every screen"),
            new("collapsed-click", "bar|icon",
                "Clicking a collapsed bar switches to its workspace, icons included, or Icons on collapsed bars bring their window up"),
            new("full-screen", "step|top",
                "Step aside for full-screen windows (the floating bar goes behind a video or game on its screen), or Stay on top of full-screen windows"),
            new("claude-skill", "on|off",
                "Settings' \"Teach Claude Code\" setting: keep ~/.claude/skills/deskbar/SKILL.md written, or remove it"),
            new("claude-tasks", "on|off",
                "Settings' \"Claude Code sessions keep their tasks in the task list\" setting: keep Deskbar's SessionStart,\n"
                + "      UserPromptSubmit and SessionEnd hooks in ~/.claude/settings.json, or remove them (off while\n"
                + "      claude-skill is off)"),
            new("claude-resume", "on|off",
                "Settings' \"Resume the sessions of open tasks after a restart or a crash\" setting: wake an open task's Claude\n"
                + "      session with claude --bg --resume when claude agents no longer lists it, or leave it ended (off while\n"
                + "      claude-tasks is off)"),
            new("claude-permissions", "on|off",
                "Settings' \"Answer Claude's permission questions in Deskbar\" setting: put a background session's\n"
                + "      permission questions on its task's page with Allow and Deny, beside the terminal's own dialog\n"
                + "      (off by default; off while claude-tasks is off; shown only in the Inbox look)"),
            new("claude-plan-choice", "on|off",
                "Settings' \"Let sessions choose how to carry out a plan\" setting: a session that writes a plan picks\n"
                + "      Subagent-driven or Native itself and says why, instead of asking you (on by default; off while\n"
                + "      claude-tasks is off)"),
            new("claude-own-sessions-only", "on|off",
                "Settings' \"Only sessions started from Deskbar get a task\" setting: a session you start yourself, in VS Code\n"
                + "      or a terminal, is offered no task and not adopted, unless it joins one itself; a task it already has stays\n"
                + "      until you close it (off by default; off while claude-tasks is off)"),
            new("claude-shorten-titles", "on|off|status",
                "Manage's \"Let Claude shorten a long title you typed\" setting: a task's first session renames a title\n"
                + "      longer than 60 characters to a few words, your words kept as the chat's first message (off by default:\n"
                + "      a title you type stays as typed; off while claude-tasks is off)"),
            new("claude-model", "[<model>]",
                "the model every Claude session started on a task runs on, an alias (opus, sonnet, fable) or a model's\n"
                + "      full name; opus until set. Without a name it says what is set. A running session keeps its own"),
            new("claude-max-sessions", "[<n>]",
                "Settings' \"Run at most ... task sessions at once\" setting: how many Claude task sessions Deskbar lets run\n"
                + "      before its own resumes and starts wait their turn (your own clicks and comments are not held); 10\n"
                + "      until set, at least 1. Without a number it says what is set"),
            new("keep-warm", "on|off|status",
                "Settings' \"Keep waiting sessions' caches warm\" setting: about 50 minutes after the last call of a session whose\n"
                + "      task asks you something, or whose work waits behind the cap, Deskbar sends it one tiny turn so its prompt\n"
                + "      cache lives on and your answer does not reload the whole conversation (on by default; off while\n"
                + "      claude-resume is off). status lists the sessions kept warm and what the rounds wrote this window"),
            new("question-sound", "[on|off|status]",
                "Settings' \"Play a sound when a task asks you something\": Windows' notification sound, once, when a task\n"
                + "      starts waiting on you or a permission question comes up (off by default). A burst rings once.\n"
                + "      status, or no word, says what is set"),
            new("voice-language", "[detect|english|georgian|status]",
                "Settings' voice notes Language: which language a note spoken into a task box is in, or detect (the\n"
                + "      default) to let Whisper choose between English and Georgian for each note. status, or no word,\n"
                + "      says what is set"),
            new("voice-keep", "[on|off|status]",
                "Settings' \"Keep recordings with the task\": a voice note's recording is saved with the task or comment\n"
                + "      and plays from a chip in the thread (on by default); off, it is deleted once its words are in the box.\n"
                + "      status, or no word, says what is set"),
            new("voice-microphone", "[list|default|<name>|status]",
                "Settings' voice notes Microphone: which microphone a note records from. default follows Windows'\n"
                + "      default microphone (the setting until changed); a name picks that one, and any part of a name that\n"
                + "      matches only one microphone will do. list shows the microphones Windows has; status, or no word,\n"
                + "      says what is set"),
            new("voice-gemini", "[georgian|always|never|status]",
                "Settings' voice notes Gemini setting: which notes Google's Gemini CLI writes down instead of Whisper.\n"
                + "      georgian (the default) sends notes in Georgian, always every note, never none. The recording goes to\n"
                + "      Google under your Google sign-in; a missing, failing or slow CLI hands the note to Whisper.\n"
                + "      status, or no word, says what is set"),
            new("intake", "[list | add <owner/repo> | remove <owner/repo>]",
                "Settings' \"Team intake\" box: the repositories whose open issues with the label claude and no assignee\n"
                + "      this PC's Claude inbox takes, assigning each to your gh login, claiming it and starting a task on it.\n"
                + "      list, or no word, shows them; add and remove change one (any case; a repository is kept once)"),
            new("duet-chat", "[<id or link> | off | status]",
                "Settings' \"Claude Duet chat\" box: the chat your project assistants message when a task needs you, by its\n"
                + "      session id (session_...) or its claude.ai link. Until it is set, and after off, they send Duet nothing.\n"
                + "      status, or no word, says what is set"),
            new("main-pc", "[status | this]",
                "Settings' \"Main PC\": the one PC of your gh login that takes GitHub issues and pull requests labelled claude\n"
                + "      (and the team intake); every other PC leaves them alone, and until you pick one, no PC takes them. this\n"
                + "      makes this PC the main one (never a PC that runs Claude sessions for another). status, or no word, says\n"
                + "      which PC this one last read as main"),
            new("task-issues", "[list | on <owner|owner/repo> | off <owner|owner/repo> | clear <owner|owner/repo>]",
                "which owners and repositories get a GitHub issue of their own for each task. A repository's switch beats its\n"
                + "      owner's, and an owner's covers only its private repositories: a public one is on only by its own switch.\n"
                + "      With none, a private repository of your own login is on and the rest off. clear removes a switch.\n"
                + "      list, or no word, shows both"),
            new("repo", "[list | set <owner/name> --merge-is-enough | set <owner/name> --no-merge-is-enough]",
                "per-repository settings. --merge-is-enough: a merged pull request of the repository ends its change with no\n"
                + "      deploy step (no hollow ring, no deploy reminder, task done right after the merge); --no-merge-is-enough\n"
                + "      takes it back. list, or no word, shows the repositories that have it"),
            new("remote", "[status]",
                "the link to another PC (docs/superpowers/specs/2026-12-07-remote-sessions-design.md): both sides' state, the\n"
                + "      endpoint, the peer and its Deskbar version, when it was last seen, and the line Settings shows, as JSON.\n"
                + "      The client side is servers, one entry per paired server with its id and machine name, its host (os,\n"
                + "      machine, Deskbar version, labels) and its last load report: cpu, memoryUsed and memoryTotal in bytes,\n"
                + "      disk, claudeSessions, claudeWorking (in a turn, what the cap counts), claudeMemory, cap, busy (the\n"
                + "      server's own verdict, null when not busy), at (the server's clock) and received (this PC's). Each\n"
                + "      server also has placement: whether a start under auto could go to it now (candidate) and why not.\n"
                + "      overflow gives the overflow line, as remote overflow status does"),
            new("remote", "server on|off",
                "Settings' \"Run Claude sessions for another PC\": this PC listens, on the private address and port set in\n"
                + "      Settings, for the other one to dial in. A setting; works without the link running"),
            new("remote", "code",
                "server: a one-use pairing code (valid ten minutes) and the endpoint the other PC dials, as JSON"),
            new("remote", "pair <endpoint> <code>",
                "client: pair with the server at <endpoint> using its code, beside any server already paired; pairing the same\n"
                + "      server again replaces its pairing. Answers at once; the outcome shows in remote status"),
            new("remote", "unpair [<server>]",
                "client: drop the pairing with that server, by machine name or id. With no name, the only paired server;\n"
                + "      with several, it says which there are"),
            new("remote", "forget", "server: forget the paired client, which must then pair again"),
            new("remote", "hosted",
                "server: the sessions this PC runs for the paired client, as its own bar and tasks panel show them, as JSON:\n"
                + "      the client's name, the summary line, and per session its task id, title, status line, state, working,\n"
                + "      short id, worktree, repo and memory (claude and every process it started). Read-only"),
            new("remote", "root <path>|clear",
                "Settings' \"Root folder for remote work\": where the server puts the other PC's work. A full path, or clear"),
            new("remote", "repos <path>|clear",
                "Settings' \"Root folder for my repos\" (the folder the New workspace dialog offers). A full path, or clear"),
            new("remote", "run-on <folder> auto|here|server|<machine>",
                "where the task sessions of the repo at <folder> start. auto, the default: the paired server with the most\n"
                + "      free memory that has room, and this PC only as the overflow (see remote overflow); with no server\n"
                + "      paired, this PC. here: always this PC. server: any server, never this PC, waiting while none has\n"
                + "      room. A server's machine name or label: that server only, waiting while it has no room. busy, an\n"
                + "      older word, means auto. A server needs the repo on GitHub and pushed; a folder with uncommitted\n"
                + "      changes or unpushed commits starts here and says why"),
            new("remote", "overflow [on|off|status]",
                "whether a start under auto may run on this PC when no server has room (on by default). It does only while\n"
                + "      this PC is under all three overflow lines. status, or no word, gives the lines and this PC's\n"
                + "      CPU and memory averages and sessions in a turn now, as JSON"),
            new("remote", "overflow cpu|memory|sessions <n>|default",
                "the overflow lines: the CPU average (10 to 100) and the memory-in-use average (30 to 99), both over the\n"
                + "      machine-busy window, and the sessions in a turn on this PC (1 to 50). Until set, or after default, each\n"
                + "      is this PC's ordinary gate: the machine-busy thresholds and claude-max-sessions, so a start no server\n"
                + "      can take runs here whenever this PC would run it anyway. A start overflows here only while this PC is\n"
                + "      under all three"),
            new("remote", "labels [<a,b,...>|clear]",
                "words a task can name with --on to need a machine that has them: on a server, sent to its client, beside\n"
                + "      its OS (windows or linux, a label already); on the PC that keeps the task list, they let it take such\n"
                + "      a task itself when no server with the label has room. Lower case, comma-separated; clear removes them;\n"
                + "      no word shows them. The client sees a server's change once the link reconnects, which the server\n"
                + "      makes happen at once"),
            new("remote", "hints [<text>|-|clear]",
                "what each machine is for, in your words, read by the check that decides where a new task starts\n"
                + "      (e.g. \"migrations in the stock repo run on IT-PC094, it reaches the stock database\"); - reads the text\n"
                + "      from stdin; clear removes them; no word shows them"),
            new("usage", "",
                "the Claude account's usage as last read: how much of the five-hour window and of the week is used, when\n"
                + "      each resets and when it was read. Read with a tiny Haiku request when Deskbar starts and while Claude\n"
                + "      sessions run or wait; it counts every use of the account, claude.ai and other computers included.\n"
                + "      Between readings it is reckoned from this computer's transcripts: the estimate now, the dollars a\n"
                + "      point it was reckoned at, and how fast the window is being spent. Then the pace: how many sessions\n"
                + "      Deskbar's own work may keep busy now so the window lasts until it resets, and why"),
            new("usage-pace", "on|off",
                "Settings' \"Pace sessions to the usage limit\": Deskbar's own resumes, starts and messages are held to what\n"
                + "      the five-hour window can afford until it resets, under claude-max-sessions (on by default). Off, they\n"
                + "      go up to claude-max-sessions, but still wait while usage is inside the reserves. Your own clicks,\n"
                + "      comments and messages to the manager are never held"),
            new("usage-reserve", "[<percent>]",
                "the share of the five-hour window Deskbar's own work never spends, kept for you; 15 until set, 0 to 90.\n"
                + "      It shrinks to 5 over the last two hours before the reset, since what is left then is lost anyway.\n"
                + "      Without a percent it says what is set"),
            new("usage-reserve-week", "[<percent>]",
                "the share of the week Deskbar's own work never spends, kept for you; 10 until set, 0 to 90. Without a\n"
                + "      percent it says what is set"),
            new("machine-busy", "[on|off|status]",
                "Settings' \"Hold Deskbar's work while the machine is busy\": while the CPU or memory in use averages over its\n"
                + "      threshold for the window, Deskbar's own starts, resumes and messages wait, and working background\n"
                + "      sessions are asked once to finish their step and wait, then told to carry on one at a time once it\n"
                + "      calms down (on by default). Your own clicks and comments are never held. status, or no word, gives\n"
                + "      the settings, the averages now, what the last pause did to the CPU and the tasks it holds (holding)"),
            new("machine-busy-cpu", "[<percent>]",
                "the CPU average that makes the machine busy; 80 until set, 30 to 100. It stays busy until the average\n"
                + "      falls 20 points under it. Without a percent it says what is set"),
            new("machine-busy-memory", "[<percent>]",
                "the memory-in-use average that makes the machine busy; 90 until set, 50 to 99. It stays busy until the\n"
                + "      average falls 5 points under it. Without a percent it says what is set"),
            new("machine-busy-minutes", "[<n>]",
                "the window the machine-busy averages are taken over, in minutes; 2 until set, 1 to 30. Without a number\n"
                + "      it says what is set"),
            new("cleanup", "[--dry-run|report]",
                "starts removing the worktrees closed tasks left behind, in the background, and answers at once;\n"
                + "      --dry-run only judges. `cleanup report` says what the last finished sweep removed and what it kept\n"
                + "      and why, or that one is still running. It runs with worktree-cleanup off too"),
            new("worktree-cleanup", "[on|off|status]",
                "whether Deskbar removes closed tasks' worktrees by itself (on by default): after a closed task's session\n"
                + "      stops and every 6 hours"),
            new("usage", "investigate [<note>]",
                "look into the last half hour's token use: Deskbar adds a task in the Deskbar workspace with a digest of\n"
                + "      who spent what, and starts its usage investigator on it, which says whether it was waste and, if so,\n"
                + "      asks you what to do and alerts the manager. While one is open, a line goes on its task instead"),
            new("usage", "audit [previous | <from> <to> | <yyyy-MM-dd> <from> <yyyy-MM-dd> <to>] [--explain]",
                "where the five-hour window's points went, the usage line's audit button: Deskbar reads this computer's\n"
                + "      transcripts and the usage log and writes a table on a task in the Deskbar workspace (points by cause\n"
                + "      and by task, its own spend against yours, what was avoidable, and whether keep-warm, compaction and\n"
                + "      the pace did their job). The current window by default; previous takes the one before; two local\n"
                + "      times (HH:mm) take any range. A second audit of the same window adds a line to the same task.\n"
                + "      --explain then starts a short Haiku session that puts it to you in words, as a question on the task;\n"
                + "      --explain alone explains the last audit without a new table (the button's right-click item)"),
            new("usage", "alert <text>|- --session <session>",
                "for the usage investigator only, once per investigation: wake today's manager to put <text> to you (no\n"
                + "      manager today: the investigation's task is marked urgent instead)"),
            new("usage", "log [--since <span>] [--task <id>] [--kind <kind>]",
                "the usage log: every reading, pace change, alarm trip, hold, task held back and let go, message held for\n"
                + "      a slot, start past the pace, keep-warm ping, compaction and wake, each with why, oldest first in local\n"
                + "      time. --since takes 30m, 2h or 1d (2h when left out); --task keeps one task's lines; --kind one of\n"
                + "      reading, pace, alarm, hold, waits, goes, message, anyway, keep-warm, compact, wake. Kept 14 days"),
            new("usage-investigator-model", "[<model>]",
                "the model the usage investigator runs on, an alias (sonnet, haiku, opus) or a full name; sonnet until set"),
            new("usage-investigations-per-day", "[<n>]",
                "how many usage investigations a day may start a session for; past that a trip writes its digest only.\n"
                + "      4 until set, 0 for digests only; `usage investigate` by hand is not counted against it"),
            new("usage-alarm", "",
                "the usage alarm's six signals as the last 30-second sum of this computer's transcripts left them: each\n"
                + "      one's value, what it trips at (or off) and whether it is tripped. A signal that trips hands the last\n"
                + "      half hour to the usage investigator, once until it clears"),
            new("usage-alarm", "<signal> <value>|off|default",
                "set what a signal trips at: fast-burn (points in 15 minutes, 15), reload-storm (cold reloads of\n"
                + "      Deskbar's own wakes in 10 minutes, 5), runaway (one session's points in 15 minutes, 6), empty-wakes (Deskbar's wakes in 30\n"
                + "      minutes that ended within 7 calls, 3), early-limit (% used with over 90 minutes to the reset, 95),\n"
                + "      spent-elsewhere (points between two readings this computer does not explain, 10)"),
            new("usage-alarm", "test <signal>",
                "trip a signal by hand, as the live check of the alarm: the usage investigator gets it as a real trip,\n"
                + "      its cooldown and day's cap included, and reload-storm and early-limit hold as a real trip does"),
            new("usage-hold", "",
                "whether the usage alarm holds Deskbar's own work and why: reload-storm or early-limit\n"
                + "      tripping sets the usage pace to 0 for every start and resume but yours, until 30 minutes after none is\n"
                + "      tripped any more. Nothing that runs is stopped"),
            new("usage-hold", "off",
                "let go of the hold now; a signal still tripped does not hold again, only a fresh trip does"),
            new("memory", "investigate [<note>]",
                "look into what holds the memory: Deskbar adds a task in the Deskbar workspace with a snapshot of the\n"
                + "      programs holding most and which Claude session started each, and starts its memory investigator on\n"
                + "      it, which frees what a session left idle or asks you. While one is open, a line goes on its task instead"),
            new("memory", "processes [<pid>|<name>] [--session <session>]",
                "the memory snapshot taken now: memory in use, the programs holding most, the largest processes with their\n"
                + "      command lines and which Claude session and task owns each. With a process id: that process, what\n"
                + "      started it and what runs under it; with a program's name: every process of it. --session is\n"
                + "      accepted and ignored"),
            new("memory", "stop <pid> [--approved] --session <session>",
                "for the memory investigator only: end that process and everything under it, if a Claude session started it\n"
                + "      and it has no window. --approved is for a pid named in the investigator's question that the user replied to"),
            new("memory", "alert <text>|- --session <session>",
                "for the memory investigator only, once per investigation: wake today's manager to put <text> to you (no\n"
                + "      manager today: the investigation's task is marked urgent instead)"),
            new("memory-investigator-model", "[<model>]",
                "the model the memory investigator runs on, an alias (sonnet, haiku, opus) or a full name; sonnet until set"),
            new("memory-investigations-per-day", "[<n>]",
                "how many memory investigations a day may start a session for; past that a trip writes its snapshot only.\n"
                + "      4 until set; 0 turns automatic memory trips off. `memory investigate` by hand skips the cap and the quiet gap\n"
                + "      (never the one-open-at-a-time rule), starts a session even at 0, and counts toward the day's four for later trips"),
            new("focus-ring", "on|off",
                "Outline the focused window in its workspace's colour, and the window in front on each other screen in dim white"),
            new("spill-limit", "[<n>|off]",
                "Settings' \"Spill to a new workspace past ... windows\": a new window that lands in a workspace already holding\n"
                + "      this many windows goes to \"<name> 2\" instead, made beside it in its group and removed once empty, and\n"
                + "      you go with it if you were on that workspace. 10 until set; 0 or off turns it off. Without a number it\n"
                + "      says what is set"),
            new("see-through", "on|off",
                "Let the desktop show faintly through the floating bar behind workspaces you have not used lately, or keep it flat"),
            new("theme", "midnight|paper",
                "The colours of the bar, the tasks panel and its chat: midnight is dark, paper is light. Applies when Deskbar next starts"),
            new("previous-workspace", "on|off",
                "Show the previous workspace (\"↩ <name>\") at the end of every screen strip, in the titled list and on the taskbar, or hide it\n"
                + "(until chosen: on while the window list is on the screens and the taskbar auto-hides)"),
        ]),
        new("Tray menu: Claude account", [
            new("claude-account", "[list]",
                "the Claude sign-ins Deskbar keeps, as JSON: number, email, organization, plan, which one Claude Code\n"
                + "      uses now, and until when each sign-in holds. Listing remembers the signed-in account first"),
            new("claude-account", "use <number|email>",
                "sign Claude Code in to a stored account, as /login would, with no browser. New sessions use it"),
            new("claude-account", "forget <number|email>", "drop a stored account; the signed-in one cannot be dropped"),
            new("claude-account", "sign-in",
                "sign in to Claude with no terminal: the browser opens and finishes it. Adds an account,\n"
                + "      or signs in again after the login expired; the account is remembered once signed in"),
        ]),
        new("Diagnostics", [
            new("dump", "", "Save debug dump: write a diagnostics file (screens, the bar, every window in z-order) and print its path"),
            new("report", "<text>|- [--session <id>]",
                "Report a problem…: send the text to Deskbar's developers with a debug dump of this moment, as the\n"
                + "      window's Send does. The report window opens filled in and sending, and shows the report's\n"
                + "      reference or why it failed; the reply is the report's id. - reads the text from stdin.\n"
                + "      --session: a Claude session reporting on its own: no window and no dump; the reference\n"
                + "      goes on its task as a folded line"),
        ]),
    ];

    public static IEnumerable<Command> All => Sections.SelectMany(s => s.Commands);

    public static bool IsVerb(string verb) => All.Any(c => c.Verb == verb);

    // Written the way the usual caller types it: through deskbar.cmd, which adds `ctl` itself. The
    // help used to say "TaskSpaces ctl <command>", and an agent following that literally through the
    // batch file would have sent "ctl ctl". The exe's own form is named once, in the header.
    const string Caller = "deskbar.cmd";

    public static string LineFor(string verb) =>
        string.Join("\n", All.Where(c => c.Verb == verb).Select(c => $"usage: {Caller} {c.Verb} {c.Arguments}".TrimEnd()));

    const string Footer =
        """
        placement, for create, move --create and start --create (at most one; none means the end of the bar):
          --group <group>         the bottom of that group
          --position <n>          top-level row n of the bar, a whole group counting as one row
          --before <workspace>    just before it, joining its group if it has one
          --after <workspace>     just after it, the same way

        --wait <seconds>          on any command: retry while the answer is exit 3 (a window not open yet)

        Workspaces and groups are named as they appear on the bar (case does not matter). Windows are
        named by the hwnd that `windows` prints. Colours: a palette name (indigo, plum, steel, violet,
        teal, orchid, amber, slate, rust), #RRGGBB, none (transparent) or default (by position).

        exit codes: 0 done, 1 refused, 2 Deskbar is not running, 3 no window matched
        """;

    // A blank line between sections, so the menu headings can be found by eye in a terminal.
    public static string Text { get; } =
        $"usage: {Caller} <command> [arguments]\n"
        + "   (%APPDATA%\\Deskbar\\deskbar.cmd; the exe itself takes the same as: Deskbar.exe ctl <command>)\n\n"
        + string.Join("\n\n", Sections.Select(s =>
            $"{s.Title}:\n" + string.Join("\n", s.Commands.Select(c => $"  {(c.Verb + " " + c.Arguments).TrimEnd()}\n      {c.Description}"))))
        + "\n\n" + Footer;
}
