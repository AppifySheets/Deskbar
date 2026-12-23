using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Deskbar.App;

// Deskbar's entries in Claude Code's ~/.claude/settings.json (see ClaudeSkill for why they exist): two that ask for the
// user (Notification, Stop) while "Teach Claude Code about Deskbar" is on, and four more (SessionStart,
// UserPromptSubmit, SessionEnd, PostToolUse for `gh pr create`, `gh pr edit`, `gh issue create`, `gh pr comment`, `gh issue comment`, `gh api` on comments, `task ask` and `task comment` only, see CreatingCommands,
// PostToolUse for the Skill tool, see SkillEntry, and PreToolUse plus PostToolUse
// for the AskUserQuestion dialog, see DialogEntry) while Claude Code sessions also keep their tasks (AppState.ClaudeTasksInEffect; design
// docs/superpowers/specs/2026-11-22-tasks-board-design.md, "Who gets it"). Each runs a script that hands the event's
// JSON to `claude-hook`; the event's name is in the JSON.
//
// TWO SCRIPTS, NOT ONE (Ruling 35, review of Task 7, I-3). The ask events run claude-hook.cmd, the name every Deskbar
// since the hooks were added knows; the task events run claude-task-hook.cmd, a name no older build knows. That matters
// when Petre swaps back to an older Deskbar: an older build recognises its entries by "claude-hook.cmd" in the command
// and rewrites claude-hook.cmd to run `attention`, so task entries pointing at claude-hook.cmd would blink the bar on
// every session start, prompt and end. Pointing at claude-task-hook.cmd, it neither counts them as its own nor rewrites
// the script, and the script keeps running `claude-hook`, which an older Deskbar refuses as an unknown command: the
// refusal goes to stderr, the script sends that to nul and exits 0, and nothing blinks and the session reads nothing.
//
// That file is the user's, and Claude Code's, and holds everything from permissions to the model, so this is careful
// in the ways the file deserves:
//
//   * Only Deskbar's own entries are added or removed, recognised by either script's name in their command. Every
//     other hook, Petre's bell on Notification and Stop included, stays exactly where it is.
//   * Written only when something changes, so a Deskbar that starts every morning does not rewrite the file every
//     morning.
//   * Before the FIRST change, the file as it was is copied to settings.json.deskbar-backup, once.
//   * A file that does not parse as strict JSON (comments, a half-written save, a repeated key) is left alone and
//     traced: rewriting it through a parser would drop what the parser skipped. Sync then returns false.
//   * The same for a "hooks" value that is not an object, and an event's value that is not an array (review of Task 7,
//     M-3): Claude Code would not read them as hooks either, but they are the user's, so they are left as they are and
//     traced, never replaced. The other events are still kept in step, and Sync returns false.
//   * A foreign entry of an odd shape (a string, null, a command that is not a string) is kept and skipped: it is not
//     Deskbar's, and it does not stop Deskbar's own from being added.
//   * Written to a temporary file and moved over the original, so a crash mid-write cannot leave half a file.
static class ClaudeHooks
{
    // Notification: a permission prompt, or a session left waiting for input. Stop: a reply finished. Both ask for the
    // user, so they stay while the skill is on whatever the task setting says.
    static readonly string[] AskEvents = ["Notification", "Stop"];

    // A session starting (or resuming, clearing, compacting), each prompt Petre sends, and a session ending: how a session
    // joins or creates its task and keeps it (Task 8). No matcher, so SessionStart fires for every source.
    static readonly string[] TaskEvents = ["SessionStart", "UserPromptSubmit", "SessionEnd"];

    static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        // Keep non-ASCII and characters like + and < as they are rather than \u-escaping a file people read.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // True when the file now matches what was asked: hooks added or removed, nothing to do, or no file with the setting
    // off. False when anything was left alone because it cannot be read as hooks (see above), so the caller can tell.
    // `on` is "Teach Claude Code about Deskbar"; `tasks` adds the task events, and only counts while `on` does, so the
    // teaching turned off takes every entry of Deskbar's. `askCommand` runs claude-hook.cmd, `taskCommand`
    // claude-task-hook.cmd (the header says why two).
    //
    // `imagesRule` (ImagesRule) is the one PERMISSION entry Deskbar keeps beside its hooks, in permissions.allow, on the
    // same terms as the task events (docs/superpowers/specs/2026-11-24-task-images-design.md, "Can a session read the
    // file?"). Pictures Petre pastes into a task live in %APPDATA%\Deskbar\task-images, outside every session's folder,
    // and a session in default permission mode stops at a prompt before reading one (measured 2026-11-24; auto mode reads
    // it). A woken session stuck at a prompt defeats the point, so Petre agreed (2026-11-24) to a Read rule for that one
    // folder and nothing else. It is recognised as Deskbar's by its shape (Read(// ... /Deskbar/task-images/**)), so a
    // rule for an older state folder is replaced and the user's own rules, task-images ones included, are never touched.
    //
    // `waitCommand` runs claude-hold-hook.cmd (claude-wait-hook.cmd before task 10b92dfd): a SECOND entry of Deskbar's on Stop, beside the ask entry, on the same terms
    // as the task events (a comment wakes its session; plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md,
    // Task 4). It carries `"asyncRewake": true`, so Claude Code lets it run on after the turn and wakes the session when
    // it exits 2, and `"timeout"` a month (CommentInbox.WaiterTimeout, measured accepted), so the waiter outlives an idle
    // session's long silences. Null leaves it out (the tests that predate it).
    //
    // `permissionCommand` runs claude-permission-hook.cmd: Deskbar's entry on PermissionRequest (Allow / Deny from a task's
    // page; PermissionEntry), on the same terms as the task events and only while its own setting is on. Null puts the
    // plain task-script entry there instead, which only notes what a permission dialog is about (task b310a649).
    //
    // `mailCommand` runs claude-mail-hook.cmd: one more PostToolUse entry, with NO matcher, so it runs after every tool call
    // and hands a working session a comment that arrived while it works (task 7bd78518, ClaudeSkill.MailScript). On the
    // task events' terms. Null leaves it out (the tests that predate it).
    //
    // `startWaiter` puts the SAME waiter entry on SessionStart too, after the task script's (Deskbar task 9884f7ec). A
    // waiter used to start only when a turn ended, so a session that started or resumed with nothing to do had none: a
    // click that opens a task's session in a terminal resumes it with no message, it sits idle at its prompt, and the
    // user's Reevaluate and comments seconds later went into an inbox nothing read (measured on 2026-12-05, task 4a2aae40's
    // session 9fcaeab3: resumed 11:13:49, Reevaluate 11:14:18 and two comments at 11:16, no turn). A terminal or VS Code
    // session cannot be restarted from outside, so nothing else could reach it. With a waiter from its start, it wakes
    // with the first message like any idle session. Only with `waitCommand`, for a Claude Code measured to run it there
    // (ClaudeVersion.SupportsStartWaiter); RemoteControl.ClaudeWait registers it only for a start that means a new process
    // or a cleared conversation, never a compaction inside a turn.
    //
    // `retryCommand` runs claude-retry-hook.cmd (task 686bc5c6, Core's RefusedCalls): with it AND the permission entry, a
    // PermissionDenied entry on the task script records a call auto mode refused, and a PreToolUse entry with NO matcher
    // (any tool's call may be refused) sends that call to the user's approval when the session makes it again. Null, or
    // the permission card off, leaves both out (the tests that predate it).
    internal static bool Sync(bool on, bool tasks, string settingsPath, string askCommand, string taskCommand, string? imagesRule = null,
        string? waitCommand = null, string? permissionCommand = null, string? mailCommand = null, bool startWaiter = false,
        string? retryCommand = null)
    {
        JsonObject root;
        string? original = null;
        if (File.Exists(settingsPath))
        {
            // Empty when the file went between the check and the read: it then does not parse and is left alone.
            original = Deskbar.Hosting.ClaudeFiles.Read(settingsPath) ?? "";
            try
            {
                // A repeated key anywhere in the file is an error here, not "the last one wins": rewriting the file
                // would silently drop the other value.
                root = JsonNode.Parse(original, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
                    as JsonObject ?? throw new JsonException("not an object");
            }
            catch (JsonException e)
            {
                ClickTrace.Write($"claude hooks: {settingsPath} left alone, it does not parse as JSON (or repeats a key): {e.Message}");
                return false;
            }
        }
        else if (on) root = [];
        else return true;

        if (root["hooks"] is { } odd && odd is not JsonObject)
        {
            ClickTrace.Write($"claude hooks: {settingsPath} left alone, its \"hooks\" is not an object");
            return false;
        }

        var (hooksChanged, hooksComplete) = Apply(root, Wanted(on, tasks, askCommand, taskCommand, waitCommand, permissionCommand, mailCommand, startWaiter, retryCommand));
        var (ruleChanged, ruleComplete) = imagesRule is null ? (false, true) : ApplyRule(root, on && tasks, imagesRule);
        var (changed, complete) = (hooksChanged || ruleChanged, hooksComplete && ruleComplete);
        if (!changed) return complete;

        if (original is not null)
        {
            var backup = settingsPath + ".deskbar-backup";
            if (!File.Exists(backup)) File.WriteAllText(backup, original);
        }
        // Replaced the way Claude Code's other files are (Deskbar.Hosting.ClaudeFiles, task 876c2b47): a plain move over
        // settings.json is refused while any running session has it open.
        Deskbar.Hosting.ClaudeFiles.Replace(settingsPath, root.ToJsonString(Indented));
        ClickTrace.Write($"claude hooks {(on ? $"set ({(tasks ? "with" : "without")} the task events) in" : "removed from")} {settingsPath}");
        return complete;
    }

    // Every event Deskbar may hold an entry on, and the entries it should hold there now, in order (none: take ours out).
    // Stop holds two while the task events are on: the ask entry, then the comment waiter (see Sync). SessionStart holds
    // the task entry and, with `startWaiter`, the waiter after it (task 9884f7ec).
    static IReadOnlyList<(string Name, IReadOnlyList<JsonObject> Entries)> Wanted(bool on, bool tasks, string askCommand, string taskCommand, string? waitCommand,
        string? permissionCommand, string? mailCommand, bool startWaiter = false, string? retryCommand = null) =>
    [
        ("Notification", on ? [Entry(askCommand)] : []),
        ("Stop", on ? [Entry(askCommand), .. tasks && waitCommand is not null ? [WaitEntry(waitCommand)] : Array.Empty<JsonObject>()] : []),
        .. TaskEvents.Select(name => (name, (IReadOnlyList<JsonObject>)(on && tasks
            ? [Entry(taskCommand), .. name == "SessionStart" && startWaiter && waitCommand is not null ? [WaitEntry(waitCommand)] : Array.Empty<JsonObject>()]
            : []))),
        // The retry entry after the dialog entry: both answer nothing for AskUserQuestion unless it is a refused call.
        ("PreToolUse", on && tasks ? [DialogEntry(taskCommand), .. Retries(permissionCommand, retryCommand) ? [Entry(retryCommand!)] : Array.Empty<JsonObject>()] : []),
        // Auto mode refused a call (task 686bc5c6): recorded on the task script, so the retry entry above can ask.
        ("PermissionDenied", on && tasks && Retries(permissionCommand, retryCommand) ? [Entry(taskCommand)] : []),
        // The mail entry last (task 7bd78518): it is the only one that prints for the session, and the order does not change
        // what each entry does.
        ("PostToolUse", on && tasks ? [.. CreatingCommands.SelectMany(created => PullRequestTools.Select(tool => ToolEntry(tool, created, taskCommand))), DialogEntry(taskCommand),
            SkillEntry(taskCommand),
            .. mailCommand is not null ? [Entry(mailCommand)] : Array.Empty<JsonObject>()] : []),
        // PermissionRequest: the card's entry while the card is on (its verb notes the dialog's detail too), otherwise a
        // plain task-script entry that only notes it. Elicitation: an MCP server asking for input, noted the same way.
        // Both feed the question a dialog's Notification puts on its task (task b310a649, Core's SessionPrompt); both
        // print nothing, which leaves Claude Code's own dialog to decide.
        ("PermissionRequest", on && tasks ? [permissionCommand is not null ? PermissionEntry(permissionCommand) : Entry(taskCommand)] : []),
        ("Elicitation", on && tasks ? [Entry(taskCommand)] : []),
        // Interrupt (Claude Code 2.1.335 and later): a turn stopped by Esc, a stop request or a refused permission runs no
        // Stop hook, and this is how Deskbar hears it ended (task 5dd21d5c, RemoteControl.TurnInterrupted). No matcher, so
        // every source (user, session, system) reaches it. An older Claude Code never fires it.
        ("Interrupt", on && tasks ? [Entry(taskCommand)] : []),
    ];

    // Whether a refused call's retry asks the user (task 686bc5c6): the retry script is given, and the permission card's
    // entry is there to put the question on a page.
    static bool Retries(string? permissionCommand, string? retryCommand) => permissionCommand is not null && retryCommand is not null;

    // ALLOW / DENY FROM A TASK'S PAGE (Core's PermissionDesk; ClaudeSkill.PermissionScript). One entry with no matcher, so
    // every tool's question reaches the script, which asks Deskbar whether to put it on a page. Its `timeout` is the
    // script's own wait plus room (PermissionDesk.HookTimeoutSeconds), so the script always gives up first. It has NO
    // onFailure: the hooks reference says `onFailure: "block"` makes a failed PermissionRequest hook DENY the call, and a
    // failure here must leave Claude Code's own dialog instead, which is what a hook that prints nothing does.
    static JsonObject PermissionEntry(string command) =>
        new()
        {
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = command,
                ["timeout"] = (long)Core.Tasks.PermissionDesk.HookTimeoutSeconds,
            }),
        };

    // A QUESTION IN CLAUDE CODE'S DIALOG IS THE TASK'S QUESTION (task 493b7ba9, Core's DialogQuestion). One entry on
    // PreToolUse and one on PostToolUse, matched to the AskUserQuestion tool only, on the task script: before the dialog
    // opens its questions go on the session's task as Waiting on you, and once it returns the question is settled. The
    // matcher alone keeps every other tool call from starting a process (the docs list AskUserQuestion as a matcher).
    static JsonObject DialogEntry(string command) =>
        new()
        {
            ["matcher"] = Core.Tasks.DialogQuestion.Tool,
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command }),
        };

    // A SESSION PICKS HOW ITS PLAN RUNS (task 1d9b2ce5, Core's PlanExecution). One PostToolUse entry matched to the Skill
    // tool, on the task script, so the server sees which skill loaded and, for writing-plans while
    // AppState.ClaudePlanChoiceInEffect, tells the session to choose Subagent-driven or Native itself. It has NO `if`
    // filter: measured 2026-12-06 on Claude Code 2.1.337, `"if": "Skill(superpowers:writing-plans)"` kept the entry from
    // running at all, while the bare matcher ran and carried tool_input.skill. A session loads a few skills at most, so
    // the extra runs are cheap. The entry stays whatever the setting says, so Manage's box never rewrites settings.json;
    // with the setting off the server answers nothing.
    static JsonObject SkillEntry(string command) =>
        new()
        {
            ["matcher"] = Core.Tasks.PlanExecution.Tool,
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command }),
        };

    // A PULL REQUEST GOES ON ITS TASK (task e7aa49b1, Core's TaskPullRequests). One PostToolUse entry per shell tool,
    // on the same terms and the same script as the task events, each with Claude Code's `if` filter so it runs only for a
    // command that opens a pull request, never for the hundreds of other commands a session runs: every hook run is a
    // process and a turn on Deskbar's one-client-at-a-time control pipe. Measured 2026-11-25 on Claude Code 2.1.332 with
    // a headless probe: `echo hi` (Bash) and `Write-Output hi` (PowerShell) did not run the hook, `cd . && gh pr create
    // --help` (Bash, the second half of a compound command) and `gh pr create --help` (PowerShell) did, and both
    // tool_response objects carried stdout. Claude Code runs the hook anyway when it cannot split a command, so the
    // handler checks the command again (TaskPullRequests.Created).
    static readonly string[] PullRequestTools = ["Bash", "PowerShell"];

    // The commands whose output the PostToolUse handler reads, each filtered the same way: `gh pr create` puts the pull
    // request on the task (TaskPullRequests.Created), and `gh issue create` (task 4c1efc97) puts the issue on it as the
    // side that filed it, so Deskbar watches it for the other side's comments (TaskIssues.Created, IssueWatchPoll).
    // `*task ask*` (task 283c3505): a command that asked the user hears, right after it, that the turn needs no closing
    // report (RemoteControl.AskEndsTurn), because half the sessions send the ask's own reply to /dev/null. Unlike the two
    // above it is not a prefix, since sessions call the shim by many paths and variables ("$D" task ask ...). Measured
    // 2026-12-05 on Claude Code 2.1.337 with headless probes: the leading and middle `*` are accepted without a warning;
    // the filter fired for a heredoc ask, the 83101afc shape (shim in a variable, heredoc, `>/dev/null`, then a second
    // command), a piped ask, `task ask --again`, and PowerShell's `& .\deskbar.cmd task ask ...` with and without
    // `| Out-Null`; it did not fire for `echo hello` or `task answered`; and the additionalContext reached the model.
    // `gh pr comment*` (PR comment watch, spec docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "Rules"): a
    // session that comments on a pull request asked something there, so the pull request goes on its task as asked and
    // the comment watch wakes it with the reply (TaskIssues.Commented checks the command again). A prefix like the two
    // creates; the settings sync below rewrites the entries, so an installed Deskbar picks it up at its next start.
    // `gh issue comment*` (task a0b3ec76): the comment link it prints is remembered as the task's own (TaskIssues.Posted),
    // because the issue watch now counts an unmarked comment under the shared login as the other side's unless the task's
    // own sessions posted it. Without this entry a session's own unmarked issue comment would wake it a minute later.
    // `gh api*comments*` for the same reason: some sessions post comments through the API (TaskIssues.Posted checks that
    // the command really sends a body; a read of the comments is heard and changes nothing).
    // `gh pr edit*` (task issue button, spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button"): a session
    // that rewrites its pull request's description drops the "Start a Deskbar task" button above it, so the hook offers a
    // pull request the task lists to PullRequestButtons again (TaskPullRequests.Edited checks the command again).
    // `*claude*--bg*` (Deskbar task 2cac9192, Core's StartedSessions): a session that starts another background session
    // with `claude --bg` makes it its helper, a subtask Deskbar never writes into. Not a prefix, since the program can be
    // named by a path or run by PowerShell's `&`; StartedSessions.In checks the command again and reads the
    // "backgrounded · <short id> · <name>" line it printed.
    // `*task comment*`: a session that comments on its own task is asked whether that was its answer, which belongs in the
    // closing reply alone (RemoteControl.CommentAnswersOnce). It also fires for comment-settle and comment-edit, which the
    // handler tells apart (CommentAnswers).
    static readonly string[] CreatingCommands = ["gh pr create*", "gh pr edit*", "gh issue create*", "gh pr comment*", "gh issue comment*", "gh api*comments*", "*task ask*", "*task comment*", "*claude*--bg*"];

    static JsonObject ToolEntry(string tool, string created, string command) =>
        new()
        {
            ["matcher"] = tool,
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = command,
                ["if"] = $"{tool}({created})",
            }),
        };

    static JsonObject Entry(string command) =>
        new() { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command }) };

    static JsonObject WaitEntry(string command) =>
        new()
        {
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = command,
                ["asyncRewake"] = true,
                ["timeout"] = (long)Core.Tasks.CommentInbox.WaiterTimeout.TotalSeconds,
                // The one line Claude Code shows the user when the waiter wakes the session (task 8710ac09). Without it
                // the line reads "Stop hook feedback". Measured 2026-11-26 on Claude Code 2.1.332: shown as
                // "● <summary>". Claude Code marks the option internal, so a version without it simply shows its default.
                ["rewakeSummary"] = WakeSummary,
            }),
        };

    /// <summary>The waiter's line in the session's terminal when a comment or a Stop nudge wakes it.</summary>
    // A whole phrase since task 0a2ec478 ("deskbar word in the terminal, why?"): the bare word read like stray output. The
    // label is fixed, so it cannot say which message woke the session; the session's own first line does (WakeEcho).
    // Kept in Core, because the task page also recognises a wake by it in the transcript (ClaudeChat's IsRound).
    internal const string WakeSummary = Core.Tasks.WakeEcho.Label;

    // The change itself, on the parsed file: whether anything changed, and whether every event could be kept in step
    // (false when an event's value is not an array and was left alone).
    static (bool Changed, bool Complete) Apply(JsonObject root, IReadOnlyList<(string Name, IReadOnlyList<JsonObject> Entries)> wanted)
    {
        var changed = false;
        var complete = true;
        var hooks = root["hooks"] as JsonObject;

        foreach (var (name, want) in wanted)
        {
            if (hooks?[name] is { } value && value is not JsonArray)
            {
                ClickTrace.Write($"claude hooks: \"{name}\" left alone, it is not an array");
                complete = false;
                continue;
            }

            var entries = hooks?[name] as JsonArray;
            var ours = entries?.Where(e => IsOurs(e)).ToList() ?? [];

            // Exactly what is wanted already, in order: nothing to write.
            if (ours.Count == want.Count && ours.Zip(want).All(pair => JsonNode.DeepEquals(pair.First, pair.Second))) continue;

            // Anything of ours that is not exactly what is wanted goes: a stale path from an older Deskbar, a task event
            // still on claude-hook.cmd from before Ruling 35, an older waiter entry, or a duplicate. Then the wanted ones
            // go in, after the user's own.
            ours.ForEach(e => entries!.Remove(e));
            changed |= ours.Count > 0;

            if (want.Count > 0)
            {
                if (hooks is null) root["hooks"] = hooks = [];
                if (entries is null) hooks[name] = entries = [];
                want.ToList().ForEach(entries.Add);
                changed = true;
            }
            // An event left empty by taking ours out goes too; one the user left empty is theirs and stays.
            else if (ours.Count > 0 && entries is { Count: 0 })
                hooks!.Remove(name);
        }

        // The same for the whole "hooks" object, once nothing of anyone's is left in it.
        if (changed && hooks is { Count: 0 }) root.Remove("hooks");
        return (changed, complete);
    }

    /// <summary>
    /// The Read rule for a state folder's task-images, in Claude Code's absolute-path form: "//", the drive letter in lower
    /// case, forward slashes, then "/task-images/**". C:\Users\p\AppData\Roaming\Deskbar gives
    /// Read(//c/Users/p/AppData/Roaming/Deskbar/task-images/**), the form measured to work on 2026-11-24.
    /// </summary>
    // Built by ManagerSession.PicturesRule, the form the manager was started with until task a30c951a gave it Read everywhere.
    internal static string ImagesRule(string stateDir) =>
        Core.Tasks.ManagerSession.PicturesRule(Path.Combine(Path.GetFullPath(stateDir).TrimEnd('\\', '/'), Core.Tasks.TaskImages.Folder));

    // The images rule in permissions.allow: added once when wanted, any other rule of Deskbar's shape taken out, and an
    // allow list or permissions object left empty by taking ours out removed with it. A "permissions" that is not an
    // object, or an "allow" that is not an array, is the user's and is left alone (complete false), as for hooks.
    static (bool Changed, bool Complete) ApplyRule(JsonObject root, bool wanted, string rule)
    {
        if (root["permissions"] is { } odd && odd is not JsonObject)
        {
            ClickTrace.Write("claude hooks: \"permissions\" left alone, it is not an object");
            return (false, false);
        }
        var permissions = root["permissions"] as JsonObject;
        if (permissions?["allow"] is { } oddAllow && oddAllow is not JsonArray)
        {
            ClickTrace.Write("claude hooks: \"permissions.allow\" left alone, it is not an array");
            return (false, false);
        }

        var allow = permissions?["allow"] as JsonArray;
        var ours = allow?.Where(IsOurRule).ToList() ?? [];
        if (wanted && ours.Count == 1 && RuleOf(ours[0]) == rule) return (false, true);

        ours.ForEach(r => allow!.Remove(r));
        if (wanted)
        {
            if (permissions is null) root["permissions"] = permissions = [];
            if (allow is null) permissions["allow"] = allow = [];
            allow.Add(rule);
        }
        else if (ours.Count > 0 && allow is { Count: 0 })
        {
            permissions!.Remove("allow");
            if (permissions.Count == 0) root.Remove("permissions");
        }
        return (wanted || ours.Count > 0, true);
    }

    // Deskbar's images rule, by its shape: Read(// ... /Deskbar/task-images/**). The user's own rules never have that
    // exact ending unless they name Deskbar's own folder, which is the one Deskbar manages.
    static bool IsOurRule(JsonNode? node) =>
        RuleOf(node) is { } rule
        && rule.StartsWith("Read(//", StringComparison.Ordinal)
        && rule.EndsWith($"/Deskbar/{Core.Tasks.TaskImages.Folder}/**)", StringComparison.OrdinalIgnoreCase);

    static string? RuleOf(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var rule) ? rule : null;

    // Deskbar's entries: a command naming either of its scripts, in Deskbar's folder.
    static bool IsOurs(JsonNode? entry) =>
        CommandOf(entry) is { } command
        && (command.Contains(ClaudeSkill.HookScriptName, StringComparison.OrdinalIgnoreCase)
            || command.Contains(ClaudeSkill.TaskHookScriptName, StringComparison.OrdinalIgnoreCase)
            || command.Contains(ClaudeSkill.WaitHookScriptName, StringComparison.OrdinalIgnoreCase)
            || command.Contains(ClaudeSkill.OldWaitHookScriptName, StringComparison.OrdinalIgnoreCase)
            || command.Contains(ClaudeSkill.PermissionHookScriptName, StringComparison.OrdinalIgnoreCase)
            || command.Contains(ClaudeSkill.MailHookScriptName, StringComparison.OrdinalIgnoreCase)
            || command.Contains(ClaudeSkill.RetryHookScriptName, StringComparison.OrdinalIgnoreCase))
        && command.Contains("Deskbar", StringComparison.OrdinalIgnoreCase);

    // The command of an entry that holds exactly one command hook, which is the shape Deskbar writes; anything else is
    // not Deskbar's.
    static string? CommandOf(JsonNode? entry) =>
        (entry as JsonObject)?["hooks"] is JsonArray { Count: 1 } list
        && list[0] is JsonObject hook
        && hook["command"] is JsonValue value && value.TryGetValue<string>(out var command) ? command : null;
}
