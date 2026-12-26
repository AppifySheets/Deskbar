using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE MEMORY INVESTIGATOR'S SESSION (sections 3, 4 and 6 of docs/superpowers/specs/2026-12-05-memory-investigator-design.md).
// When memory runs out, Deskbar starts a Claude session that frees what Claude sessions started, or asks the user through
// the manager. This file is the pure half of the session, a sibling of UsageInvestigator (UsageInvestigation.cs): its
// folder, start arguments, SessionStartLine, brief and task titles. The records, the cooldown, the trips and the alert
// ride on the usage investigator's types (UsageInvestigation, UsageTrip, UsageInvestigations.Decide with its own gaps), so
// nothing here repeats them. The App half (Task 6) carries these out; the `memory` pipe verbs the brief names are Task 5.

/// <summary>The memory investigator session's folder, start arguments, brief and titles (spec section 3).</summary>
public static class MemoryInvestigator
{
    /// <summary>The folder's name under the state folder: the session's own, with nothing in it.</summary>
    public const string FolderName = "memory-investigator";

    /// <summary>The name Claude Code shows for the session.</summary>
    public const string Name = "Deskbar memory investigator";

    public static string FolderIn(string stateDir) => Path.Combine(stateDir, FolderName);

    /// <summary>
    /// Whether <paramref name="folder"/> (a caller's --from, a hook's cwd) is the investigator's folder. Same rule as the
    /// usage investigator's and the manager's: an empty <paramref name="investigatorFolder"/> matches nothing.
    /// </summary>
    public static bool IsInvestigator(string? folder, string investigatorFolder, Func<string, string> longPath) =>
        ManagerSession.IsManager(folder, investigatorFolder, longPath);

    // The shim verbs the session may run (plan Global Constraints). `memory stop` and `memory alert` are the new pipe verbs
    // (Task 5); `task close` (with --stop-claude) and `task add` carry out what the user may choose in answer, and the
    // brief limits both to his choice. No `task start`, no `usage alert`: those belong to other roles.
    static readonly IReadOnlyList<string> Verbs =
    [
        // task link (task 26df738f): the brief's TaskLink.BriefLine sends the session to it to link a task it names.
        "task show", "task comment", "task ask", "task status-line", "task done", "task add", "task close", "task link",
        "memory processes", "memory stop", "memory alert",
        // Task 3b07b250: Deskbar's own bugs it finds, reported unasked (SessionBriefing.InvestigatorReportLine).
        "report",
    ];

    // What the session must never read, on top of ManagerSession.InvestigatorDisallowedTools: Claude Code's credentials and any .env file
    // (spec section 3), wherever they are. THE LEADING "//" MATTERS: a rule path without it is taken from the session's own
    // folder, so the `Read(**/.env*)` used until Deskbar-reports #200 covered only the investigator's empty folder and left
    // every .env under the user profile readable. Probed 2026-12-25 on Claude Code 2.1.358 in dontAsk with these forms beside
    // bare Read, Glob and Grep: the Read of such a file was refused, Grep refused it by name and skipped it in a folder
    // search, Glob did not list it, and Bash was refused
    // `cat` and `head` on it. So the Read rule covers them all.
    static readonly IReadOnlyList<string> DeniedReads = ["Read(//**/.credentials.json)", "Read(//**/.env*)"];

    /// <summary>
    /// `claude --bg` for the investigator, run in its folder (section 3). As UsageInvestigator.StartArguments: the model by
    /// the setting, Remote Control held off, no MCP servers (--strict-mcp-config), permission mode dontAsk so anything not
    /// listed is refused rather than asked. The allow list is the shim verbs above, `claude agents --json`, and Read, Glob
    /// and Grep on any file. Why reads at all: on 2026-12-05 the cause was found in a program's own logs, not in Deskbar's.
    /// Everything it may run only reads, apart from the shim's own verbs. Editing, other Bash, the Agent tool and the web
    /// stay disallowed (the manager's list), plus the secrets in DeniedReads. A wake's resume is bare and keeps these limits.
    /// </summary>
    // WHY READS ARE NOT KEPT TO FOLDERS (Deskbar-reports #200). They were, to the user profile and the holding sessions'
    // folders, while the brief sends the session to "that program's own logs and cache folders", which are as often under
    // ProgramData, Program Files or another drive. A Glob there was refused (reproduced 2026-12-25, Claude Code 2.1.358),
    // so it could not look where it was told to. The profile it could always read is the most private part of the disk, so
    // the folders kept little back; the manager reads any file the same way (ManagerSession.ReadRules).
    //
    // NO RULE FOR POWERSHELL, tasklist or wmic, which the same report asked for: a rule for PowerShell or wmic cannot be kept
    // to reading. `memory processes <pid>|<name>` answers what such a query would (ProcessLook), and the brief says so.
    public static IReadOnlyList<string> StartArguments(string model, string shimPath, string firstMessage)
    {
        var shim = shimPath.Replace('\\', '/');
        return
        [
            "--bg", "--model", model, "--settings", ClaudeStart.RemoteControlOff, $"--name={Name}", "--strict-mcp-config",
            "--permission-mode", "dontAsk",
            "--allowedTools",
            "Read", "Glob", "Grep",
            .. Verbs.Select(verb => $"Bash({shim} {verb}:*)"),
            "Bash(claude agents --json)",
            "--disallowedTools", .. ManagerSession.InvestigatorDisallowedTools, .. DeniedReads,
            "--", firstMessage,
        ];
    }

    /// <summary>
    /// The line the SessionStart hook gives the investigator in place of a task session's briefing: its session id, which
    /// every `task` and `memory` command it runs must carry, since it is joined to its task only once Deskbar finds it.
    /// </summary>
    public static string SessionStartLine(string sessionId) =>
        $"Deskbar: you are Deskbar's memory investigator, and this Claude Code session is {sessionId}. "
        + $"Pass --session {sessionId} to every task and memory command you run, except task close, which takes none.";

    /// <summary>
    /// The investigator's brief, its first message (section 3): what tripped, how to read the snapshot, how to judge each
    /// holder and how cheaply, the stop, the three endings, and what it must never do. <paramref name="shim"/> is the
    /// shim's path as the session must type it.
    /// </summary>
    public static string Brief(TaskItem task, UsageTrip trip, string shim, TimeZoneInfo zone)
    {
        var id = task.Id.ToString()[..8];
        var at = TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        return string.Join("\n", new[]
        {
            $"Deskbar memory investigation, task {id} \"{task.Title}\". You are Deskbar's memory investigator: memory ran short, "
            + $"tripped {trip.Signal} at {at} ({trip.Summary}), and you find out what holds it and whether it can be freed.",
            $"Call the Deskbar shim exactly as written here (full path, forward slashes, any quotes kept), never a variable: {shim}. Pass --session <your session id> (from the SessionStart line) to every task and memory command except task close, which takes none.",
            "",
            $"1. Read the snapshot: Deskbar's first line on your task, with `{shim} task show {id}`. It is code, not a guess: memory now, "
            + "the programs holding most, the largest processes with their command lines, and which Claude session and task owns each.",
            // Deskbar-reports #206: a stop with a third of the memory available sent the session looking for a shortage.
            $"   For {MemoryInvestigations.ReapSignal}, read the line on the stop first: Claude Code goes by Windows' low-memory signal, which follows the free page list and can come "
            + "while much memory is available, as the file cache fills. If plenty was available at the signal and the commit charge was well under its limit, memory was not short: "
            + "say so with those figures and stop nothing on account of it. The figures are from just after the signal, when a large stopped command may already have given its memory back.",
            "2. For each large holder decide: working (a build or test run of a live session) or idle and swollen. Use its command line and "
            + "that program's own logs and cache folders (Read, Glob and Grep work on any folder of this PC: a server's log folder under the user profile, "
            + "the repository beside it), never a whole large file; read tails and search for what you need. "
            + $"For more on one process, `{shim} memory processes <pid> --session <id>` shows its command line, what started it and what runs under it; "
            + $"`{shim} memory processes <name> --session <id>` shows every process of that program. PowerShell, tasklist and wmic are refused, so do not try them. "
            + "`claude agents --json` lists the live Claude sessions, to tell a running session's process from one whose session is gone.",
            "3. Stop what a session started and left idle: "
            + $"`{shim} memory stop <pid> --session <id>`. It refuses what it must not stop and says why. Then `{shim} memory processes --session <id>` "
            + "to see what came back and what memory is now.",
            "4. Then one of three endings:",
            $"   - Freed it (memory is back under the calm threshold, or the holders you found are stopped): `{shim} task status-line \"<one-line finding>\" --session <id>`, "
            + $"a short `{shim} task comment - --session <id>` naming what you stopped, whose it was (session, task) and what that session lost "
            + $"(its Serena tools until /mcp reconnects, say), then `{shim} memory alert - --session <id>` with one short line on stdin so the manager tells the user, "
            + $"then `{shim} task done --session <id>`. When the cause will come back (a cache that grows again, a server every new session starts), still stop it, but also ask before task done, as in the next ending.",
            $"   - Needs the user (the holder is their own app, a whole session, or the fix is a change somewhere): `{shim} task ask - --session <id>` "
            + "with, on stdin, what you found in a few lines and at most three numbered options. Always name the pids in any question that proposes a stop. "
            + $"Then `{shim} memory alert - --session <id>` with one short line on stdin. A session with no Deskbar task cannot be closed by these verbs: for it the option is advice, the user closes it.",
            $"   - Nothing to do (memory fell back by itself before you looked): `{shim} task status-line \"<one line>\" --session <id>`, then `{shim} task done --session <id>`. No alert.",
            "5. Then stop.",
            "",
            "Never stop, resume or message another session, and never edit a file, touch git, change a setting, or change any task but your own. "
            + "When the user answers, do exactly what they chose if it is one of: "
            + $"`{shim} memory stop <pid> --approved --session <id>` for a pid named in your question (use `memory stop <pid> --approved` only for what the user chose; run it BEFORE `task answered`), "
            + $"closing a named session's task (`{shim} task close <task id> --stop-claude`, the one command without --session: the pipe refuses close in its --session form), or adding a backlog task with your findings (`{shim} task add - --session <id>`, a short title on stdin and the findings below a blank line). "
            + "Anything else, hand back to them with task ask.",
            // Task 26df738f: this session once linked the backlog task it added as http://deskbar/task/<id>, a form it
            // made up, and the click opened a dead browser tab. TaskLink now reads that form too, but say the real one.
            TaskLink.BriefLine(shim),
            // Task 3b07b250: every briefing invites reports of Deskbar's own bugs.
            SessionBriefing.InvestigatorReportLine(shim),
        });
    }

    /// <summary>
    /// The investigation task's title (section 3): "Memory 10:44: 96% in use" for the busy signal, "Memory 10:44: a command
    /// stopped for low memory" for the reap signal, "Memory 10:44: &lt;note&gt;" for a manual trip (local time).
    /// </summary>
    public static string Title(UsageTrip trip, TimeZoneInfo zone) =>
        $"Memory {TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}: "
        + (trip.Signal == MemoryInvestigations.ReapSignal ? "a command stopped for low memory" : trip.Summary);

    /// <summary>
    /// The Deskbar line a further trip adds to an open investigation (section 5): the new signal and a short snapshot
    /// (memory now, top groups), so the session and the user see memory stayed short.
    /// </summary>
    public static string FurtherTrip(UsageTrip trip, MemorySnapshot snapshot, TimeZoneInfo zone) =>
        $"Tripped again at {TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}: {trip.Signal}, {trip.Summary}. Now: {snapshot.Short()}."
        + snapshot.State.StopLine(trip.At, zone).Map(line => " " + line).GetValueOrDefault("");
}
