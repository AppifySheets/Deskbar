using System.Collections.Immutable;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHERE A CLAUDE SESSION'S TRANSCRIPT IS, AND WHETHER ITS LAST TURN WAS CUT OFF. Later tasks use the first to decide
// whether a session can be resumed at all (no transcript file, nothing to resume: "expired", which a caller checks
// with File.Exists on PathOf) and the second to decide what to say when it is resumed (a cut-off turn gets the
// "Continue from where you left off" message, a finished one gets none).
//
// No file IO lives here, so both rules are tested without a disk: PathOf builds a string, WasCutOff reads lines the
// caller supplies.
public static class ClaudeTranscript
{
    // <claudeHome>\projects\<encoded folder>\<sessionId>.jsonl. Claude Code names the project folder after the working
    // folder with every character that is not an ASCII letter or digit turned into '-' (measured):
    //   E:\repos\TaskSpaces                                  -> E--repos-TaskSpaces
    //   E:\repos\TaskSpaces\.claude\worktrees\probe-bg       -> E--repos-TaskSpaces--claude-worktrees-probe-bg
    // `claudeHome` is the folder that holds `projects`, normally %USERPROFILE%\.claude.
    public static string PathOf(string claudeHome, string folder, string sessionId) =>
        Path.Combine(claudeHome, "projects", Encode(folder), sessionId + ".jsonl");

    // Every place the transcript can be, most likely first: PathOf for the folder the session joined from, then the same
    // file name in each of Claude Code's other project folders (`projectFolders`, the full paths of the folders under
    // <claudeHome>\projects, as the caller lists them). The caller takes the first that exists.
    //
    // Why PathOf alone is not enough (task 87f899ad, 2026-11-24): Claude Code files the transcript under the folder the
    // session is working in, and a session that enters a git worktree after joining its task keeps writing there, so
    // the transcript of a session that joined from E:\repos\TaskSpaces lives under
    // E--repos-TaskSpaces--claude-worktrees-<name>. Measured on Petre's machine: 8 of 37 task sessions had their
    // transcript only in another project folder, and the thread showed them "expired" (no Open) while
    // `claude --bg --resume <id>`, run from the joined folder, woke one of them fine and put it back in its worktree.
    // The keeper read the same miss as "transcript gone" and gave up on the task.
    public static IEnumerable<string> Candidates(string claudeHome, string folder, string sessionId, IEnumerable<string> projectFolders)
    {
        var first = PathOf(claudeHome, folder, sessionId);
        return projectFolders
            .Select(project => Path.Combine(project, sessionId + ".jsonl"))
            .Where(path => !string.Equals(path, first, StringComparison.OrdinalIgnoreCase))
            .Prepend(first);
    }

    public static string Encode(string folder) =>
        new(folder.Select(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' ? c : '-').ToArray());

    // True when the transcript stops in the middle of a turn, as it does when Claude Code is killed mid-reply.
    // Only the LAST user or assistant entry decides: the turn is finished exactly when that entry is an assistant
    // message with stop_reason "end_turn". Anything else is a turn with no end:
    //   * assistant stop_reason tool_use: a tool was asked for and its result never came back
    //   * user with a tool_result: the result arrived and nothing answered it
    //   * user with a plain prompt: no reply at all (the measured crash, probes note "A crash mid-reply": the
    //     transcript ended with the user prompt and only metadata lines after it)
    //
    // Everything else in the file is metadata that follows a finished turn or is interleaved with one (system
    // stop_hook_summary and turn_duration, cost-state, last-prompt, ai-title, agent-name, attachment, api-request,
    // api-request-blob) and is skipped. Only `type` decides: api-request-blob carries a message with a role, yet it is
    // not a user or assistant entry. Lines that do not parse are skipped too, so a half-written last line is no
    // verdict. An empty or unreadable transcript is "not cut off": there is nothing to continue.
    //
    // Some type:"user" entries are not a prompt waiting for a reply, and reading them as one would make Deskbar tell
    // a session Petre stopped on purpose to carry on (final review, item 1). Shapes copied from real transcripts in
    // %USERPROFILE%\.claude\projects (2026-11-23):
    //   * an Esc interrupt is written as a user entry whose text is "[Request interrupted by user]" or
    //     "[Request interrupted by user for tool use]" (a text block in a list, after the assistant's partial
    //     reply). Petre stopped that turn himself, so it counts as FINISHED: the session is resumed without the
    //     "continue" message and waits for him.
    //   * isMeta:true entries (the <local-command-caveat> before a local slash command, a skill's injected body),
    //     isCompactSummary:true (the summary /compact writes) and isSidechain:true (a subagent's turns, which older
    //     versions wrote into the parent's file; assistant ones too) are skipped like metadata.
    //   * a local slash command (/model, /cost, /clear, /compact) writes its own name and its output as plain user
    //     entries WITHOUT isMeta: "<command-name>/model</command-name>..." and
    //     "<local-command-stdout>Set model to ...</local-command-stdout>" (measured). They run without a turn, so
    //     they are skipped too: the turn before them decides. A skill invoked as a slash command (/summary) also
    //     starts with <command-message>/<command-name>, and one cut off before its reply is then read as finished;
    //     that errs toward not continuing, the safe side.
    // Nor is the assistant entry a resume writes before its own message a reply (IsResumeFiller): it is skipped too.
    public static bool WasCutOff(IEnumerable<string> jsonLines) =>
        LastEntry(jsonLines) is { } last && !last.Finished;

    // WasCutOff, except that a turn Petre stopped from Deskbar is finished too (task e58a63c4, the Stop button).
    // `stoppedTurns` holds the ids (the entries' "uuid") of the turns Deskbar stopped, TaskSession.StoppedTurn.
    //
    // Why it is needed: Esc in a terminal writes "[Request interrupted by user]" (above), but Deskbar stops a background
    // session with `claude stop`, which kills the process and writes no such entry. Measured on 2026-11-29 (a probe
    // stopped six seconds into a long reply): the transcript then ends on the user's own prompt, no assistant entry at
    // all, which WasCutOff reads as "no reply yet". Without this, the next resume (the one right after the stop, or the
    // keeper's after a reboot) would tell the session to continue, and it would redo the very work Petre stopped.
    // Only the LAST entry is compared: once the session has a new turn, the stop is history and the usual rule decides.
    public static bool WasCutOff(IEnumerable<string> jsonLines, IReadOnlyCollection<string> stoppedTurns) =>
        LastEntry(jsonLines) is { } last && !last.Finished && !(last.Id is { } id && stoppedTurns.Contains(id));

    // The id ("uuid") of the last user or assistant entry, the one WasCutOff reads; None when there is none or it has no
    // id. Read right after a stop, it names the turn that was stopped (TaskSession.StoppedTurn).
    public static Maybe<string> LastTurnId(IEnumerable<string> jsonLines) =>
        LastEntry(jsonLines)?.Id is { } id ? id : Maybe<string>.None;

    // THE TURN AN ESC ENDED, by its marker's id: the last entry is "[Request interrupted by user]" (or "... for tool use").
    // None when the last turn ended any other way; an empty id when the marker has none. WasCutOff counts such a turn as
    // finished, since no resume may tell the session to carry on with it, so a caller that must know it was interrupted
    // asks here (KeepWarm.Interrupted, Deskbar-reports #209). Deskbar's own Stop, Hold and reserve stop can leave the same
    // marker: TaskSession.StoppedTurn then names its id, which is how the two are told apart.
    public static Maybe<string> InterruptedTurn(IEnumerable<string> jsonLines) =>
        LastEntry(jsonLines) is { Interrupted: true } last ? last.Id ?? "" : Maybe<string>.None;

    // WHETHER THE SESSION LEFT BACKGROUND SUBAGENTS (OR WORKFLOW RUNS) UNFINISHED (Deskbar-reports #209). A subagent lives in
    // its session's process. When that process ends first, the next resume brings the subagent up again: it is either
    // reported to the session as unfinished ("Background agent ... didn't finish before the previous session ended", measured
    // 2026-12-20 on CLI 2.1.353, a prompt the session answers) or, by the report on 2.1.358, restarted, each writing its
    // whole context again since a subagent's cache lives five minutes. So a resume that is only a ping must know.
    //
    // Two signs, both read from the transcript's tail:
    //   * the last turn_duration line counts some as still out (SubagentsOut). It is Claude Code's own count, and a subagent
    //     that reports later starts a new turn with a count of its own, so the last one stands;
    //   * a launch AFTER that line whose end was not reported. A turn that was stopped writes no turn_duration, so what it
    //     launched is in no count. The report is the queue-operation "enqueue" line, written once when it arrives; one
    //     report can name several subagents.
    // A count above 0 is not lowered by a report that comes without a turn after it: the safe side, since the cost is one
    // round not sent. Keep-warm rounds are read like any turn, as their turn_duration is the newest count there is.
    public static bool SubagentsLeft(IEnumerable<string> jsonLines) =>
        jsonLines.Aggregate((Counted: false, Launched: ImmutableHashSet<string>.Empty), (state, line) => SubagentMarkOf(line) switch
        {
            SubagentMark.Counted { Out: var some } => (some, ImmutableHashSet<string>.Empty),
            SubagentMark.Launched { Id: var id } => (state.Counted, state.Launched.Add(id)),
            SubagentMark.Reported { Ids: var ids } => (state.Counted, state.Launched.Except(ids)),
            _ => state,
        }) is var left && (left.Counted || !left.Launched.IsEmpty);

    // Whether the lines reach back to a turn_duration, so SubagentsLeft has a count to start from. Without one, a launch
    // earlier in a long turn is simply not in the lines, and the caller reads further back (ClaudeSessions.KeepWarmTail).
    public static bool HasSubagentCount(IEnumerable<string> jsonLines) =>
        jsonLines.Any(line => line.Contains("\"turn_duration\"", StringComparison.Ordinal) && SubagentMarkOf(line) is SubagentMark.Counted);

    // What one transcript line says about the session's subagents, for SubagentsLeft; null for every other line.
    abstract record SubagentMark
    {
        public sealed record Counted(bool Out) : SubagentMark;
        public sealed record Launched(string Id) : SubagentMark;
        public sealed record Reported(IReadOnlyList<string> Ids) : SubagentMark;
    }

    static readonly System.Text.RegularExpressions.Regex ReportedId = new("<task-id>([^<]+)</task-id>", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    // A status that ends the job: a progress note ("running", "pending") does not.
    static readonly System.Text.RegularExpressions.Regex EndStatus = new("<status>(?!running<|pending<)[^<]+</status>", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static SubagentMark? SubagentMarkOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || IsTrue(root, "isSidechain")) return null;
            return type.GetString() switch
            {
                "system" when Str(root, "subtype") == "turn_duration" => new SubagentMark.Counted(SubagentsOut(root)),
                // A launch's result: a subagent's names agentId, a Workflow's taskId; a SendMessage that started a finished
                // subagent again names resumedAgentId. A background command's carries no such status, so it never counts.
                "user" when At(root, "toolUseResult") is { ValueKind: JsonValueKind.Object } result =>
                    (Str(result, "status") == "async_launched" ? Str(result, "agentId") ?? Str(result, "taskId") : Str(result, "resumedAgentId")) is { Length: > 0 } id
                        ? new SubagentMark.Launched(id)
                        : null,
                "queue-operation" when Str(root, "operation") == "enqueue" && Str(root, "content") is { } report
                                       && report.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal) && EndStatus.IsMatch(report) =>
                    new SubagentMark.Reported(ReportedId.Matches(report).Select(match => match.Groups[1].Value.Trim()).ToList()),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // WHETHER THE LAST TURN DIED ON AN API ERROR, and if it was a usage limit, when that limit resets (task daeaa26c).
    //
    // Claude Code writes an API error as an assistant entry of its own with "isApiErrorMessage": true, a made-up model
    // ("<synthetic>") and stop_reason "stop_sequence", so WasCutOff already reads it as cut off. What it could not tell is
    // the two things that make such a session different from one killed mid-reply:
    //   * A TURN THAT ENDS ON AN API ERROR RUNS NO STOP HOOK. Claude Code runs StopFailure in its place and ignores that
    //     hook's exit code (hooks docs, "StopFailure"), so Deskbar's comment waiter, which each Stop starts, is not started
    //     again. The waiter before it may already have fired (it is what woke the session for the turn that failed), so
    //     the gen file says "a waiter is alive" while none is, and a comment put in the inbox is read by nobody.
    //     Measured on 2026-11-26, session 152ba85d: a comment woke it at 00:08 through its waiter, the turn hit the
    //     weekly limit, no Stop hook ran, and the manager's comments at 09:29 and 09:56 sat in its inbox until Petre typed
    //     in its window at 10:56.
    //   * A USAGE LIMIT SAYS WHEN IT ENDS. Every such entry measured on Petre's machine (509 of 509, 2026-11-26) carries
    //     "apiErrorParams": {"rate_limit_info": {"resetsAt": <unix seconds>, ...}} (also under "quotaLimits"), the moment
    //     the text's "resets 6am (Asia/Tbilisi)" names. Waking the session before then only hits the limit again.
    // Only the LAST user or assistant entry decides, the same entry WasCutOff reads: an error followed by a reply that
    // finished is history, not the session's state.
    public static Maybe<TurnError> LastTurnError(IEnumerable<string> jsonLines) =>
        LastEntry(jsonLines) is { Error: { } error } ? error : Maybe<TurnError>.None;

    // WHEN THE SESSION'S LAST TURN ENDED, BY ITS TRANSCRIPT (Deskbar task d9e8af73, "every slot is free"). The cap on running
    // sessions trusts a session's Stop hook over `claude agents` (ClaudeRunning's header): a session that ended its turn
    // with a Monitor or a background command still running stays listed busy/working, and only the Stop hook Deskbar
    // heard says it is idle. Those marks live in memory (TaskService.TurnsEnded), so a Deskbar restart forgets them.
    // Measured on 2026-12-15: Deskbar restarted at 10:31 to install v2.6.246, and six iam.ge sessions that had each ended
    // their turn at 10:15 to 10:20 with a Monitor on the portal's redeploy were counted as running again, 9 of a cap of 8.
    // CommentWaker then held six release-run nudges "for a free slot" for over an hour, under "Waiting for a slot",
    // while no session called the model.
    //
    // So for a session the hooks have not spoken for since Deskbar started, the transcript says it instead. Every turn
    // Claude Code finishes ends with a system "turn_duration" line, written after the Stop hooks ran (stop_hook_summary just
    // before it; measured on seven such sessions that day, the pair is always the transcript's last two lines while the
    // session idles). A turn that runs writes user, assistant or api-request lines after it. So the turn is over when the
    // last turn_duration line comes after every such line, and this answers that line's timestamp; otherwise None.
    // Kept on the safe side, as the cap's own tie is (a session not known to be idle is counted as running):
    //   * a turn_duration that names subagents or Workflow runs still out (pendingBackgroundAgentCount or
    //     pendingWorkflowCount above 0, see ClaudeChat's background reader) is no end: those subagents
    //     still call the model, as a Stop the hooks heard then is not marked either;
    //   * any user, assistant or api-request line after it, of whatever kind (a local command, a task notification taken
    //     as a prompt), reads as a turn under way, and so does a queued /compact (a model call with no user line);
    //   * sidechain lines (a subagent's, in older versions' files) are skipped, they are not the session's own turn;
    //   * lines that do not parse are skipped, so a half-written last line is no verdict either way.
    // Keep-warm rounds need no special case: each is a whole turn of its own, ending in its own turn_duration.
    public static Maybe<DateTimeOffset> TurnEndedAt(IEnumerable<string> jsonLines) =>
        jsonLines.Aggregate(Maybe<DateTimeOffset>.None, (ended, line) => TurnMarkOf(line) switch
        {
            TurnMark.Ended { At: var at } => at,
            TurnMark.Running => Maybe<DateTimeOffset>.None,
            _ => ended,
        });

    // What one transcript line says about the session's turn, for TurnEndedAt.
    abstract record TurnMark
    {
        public sealed record Ended(DateTimeOffset At) : TurnMark;
        public sealed record Running : TurnMark;
        public sealed record Nothing : TurnMark;
    }

    static readonly TurnMark NoMark = new TurnMark.Nothing();
    static readonly TurnMark RunningMark = new TurnMark.Running();

    static TurnMark TurnMarkOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return NoMark;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || IsTrue(root, "isSidechain"))
                return NoMark;
            return type.GetString() switch
            {
                // A turn_duration with no timestamp cannot date the end; it is read as no verdict, so nothing is seeded.
                "system" when Str(root, "subtype") == "turn_duration" => TimestampOf(root).HasValue && !SubagentsOut(root)
                    ? new TurnMark.Ended(TimestampOf(root).Value)
                    : RunningMark,
                "user" or "assistant" or "api-request" => RunningMark,
                // A /compact typed after the turn ended is a model call of 20 to 60 s that writes only queue-operation lines
                // until its compact_boundary (review of the branch, 130 such gaps measured): read as running, the safe side.
                "queue-operation" when Str(root, "content")?.TrimStart().StartsWith("/compact", StringComparison.Ordinal) == true => RunningMark,
                _ => NoMark,
            };
        }
        catch (JsonException)
        {
            return NoMark;
        }
    }

    static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Claude Code's own counts of what was still out when the turn ended: subagents, and Workflow runs, which it counts
    // apart (Deskbar task b67fb992) and whose agents call the model just the same.
    static bool SubagentsOut(JsonElement root) =>
        CountOf(root, "pendingBackgroundAgentCount") > 0 || CountOf(root, "pendingWorkflowCount") > 0;

    static int CountOf(JsonElement root, string name) =>
        root.TryGetProperty(name, out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) ? n : 0;

    // Keep-warm rounds are left out (task c7626c04, KeepWarm.WithoutRounds): a round's "OK" is not the session's last turn,
    // so it neither hides a cut-off turn or an API error nor makes one.
    static Turn? LastEntry(IEnumerable<string> jsonLines) =>
        KeepWarm.WithoutRounds(jsonLines)
            .Select(Entry)
            .Where(e => e is not null)
            .LastOrDefault();

    // Whether any of these lines is a user or assistant entry as LastEntry reads them, rounds included: what
    // KeepWarm.UnansweredUntil asks of the lines after a round's prompt.
    internal static bool AnyEntry(IEnumerable<string> jsonLines) => jsonLines.Any(line => Entry(line) is not null);

    // What matters about one line: whether it is a user or assistant entry and, if so, whether it ends a turn, and whether
    // it is Claude Code's own report of an API error (Error, see LastTurnError).
    // Id: the entry's "uuid", for LastTurnId and the stopped turns (null when the entry has none).
    sealed record Turn(bool Finished, TurnError? Error = null)
    {
        public string? Id { get; init; }

        // An Esc ended the turn (InterruptedTurn).
        public bool Interrupted { get; init; }
    }

    static Turn? Entry(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            return EntryOf(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The id ("uuid") of a line that LastTurnId could answer with: a user or assistant entry of the main conversation that
    // the cut-off rule reads (no sidechain, isMeta, compact summary or local slash command line). The chat reads it line by
    // line (ClaudeChat.ChatBuilder, ChatProgress.LastTurn) so the page can tell the turn the Stop button ended (task
    // 1d876eae) by the same id TaskSession.StoppedTurn holds. Null for every other line.
    internal static string? TurnIdOf(JsonElement root) => EntryOf(root)?.Id;

    // Entry, for a line already parsed.
    static Turn? EntryOf(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)) return null;
        if (IsTrue(root, "isSidechain")) return null;
        var id = root.TryGetProperty("uuid", out var uuid) && uuid.ValueKind == JsonValueKind.String ? uuid.GetString() : null;
        var turn = type.GetString() switch
        {
            "user" when IsTrue(root, "isMeta") || IsTrue(root, "isCompactSummary") => null,
            "user" => TextOf(root) switch
            {
                { } text when text.StartsWith("[Request interrupted by user", StringComparison.Ordinal) => new Turn(true) { Interrupted = true },
                { } text when LocalCommandPrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal)) => null,
                _ => new Turn(false),
            },
            // A dead login (task f106a9d2) is one such error, told apart by its "error" (ClaudeLogin's header).
            // Task c4e6d782: the entry's "error" and "apiError" codes and its text are kept too, so every other red line
            // (a server error, "Autocompact is thrashing", an organization that turned subscriptions off) can be told
            // apart and acted on (TurnErrorKinds).
            "assistant" when IsTrue(root, "isApiErrorMessage") => new Turn(false, new TurnError(ResetsAtOf(root))
            {
                At = TimestampOf(root),
                Login = StringOf(root, "error") == ClaudeLogin.ErrorCode,
                Code = StringOf(root, "error") ?? "",
                ApiError = StringOf(root, "apiError") ?? "",
                Text = TextOfAssistant(root) ?? "",
            }),
            // What a resume writes before its message is no turn (IsResumeFiller): the entry before it decides.
            "assistant" when IsResumeFiller(root) => null,
            "assistant" => new Turn(root.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("stop_reason", out var reason)
                && reason.ValueKind == JsonValueKind.String
                && reason.GetString() == "end_turn"),
            _ => null,
        };
        return turn is null ? null : turn with { Id = id };
    }

    // THE FILLER A RESUME WRITES (Deskbar-reports #212). When Claude Code resumes a session whose last entry has no reply (a
    // prompt, a tool's result, an Esc's marker), it first writes an assistant entry "No response requested." of its own
    // ("<synthetic>", stop_reason "stop_sequence", no API error), then the message it was resumed with. Read as a turn, it
    // hid the entry before it: after a held session's first keep-warm round, the last turn's id was the filler's and not
    // the stopped turn's (TaskSession.StoppedTurn), so the session read as cut off and was never warmed again.
    // Only the stop_sequence form is skipped. Claude Code also ends a turn that did run with the same words and stop_reason
    // "end_turn", which is a finished turn (all 32 entries on one machine, 2026-12-30, CLI 2.1.337 to 2.1.358: the 14 with
    // stop_sequence came right after an entry with no reply, the 18 with end_turn at the end of a turn).
    static bool IsResumeFiller(JsonElement root) =>
        At(root, "message") is { ValueKind: JsonValueKind.Object } message
        && StringOf(message, "model") == "<synthetic>"
        && StringOf(message, "stop_reason") == "stop_sequence"
        && TextOfAssistant(root) == "No response requested.";

    // The openings a local slash command's own entries start with (see WasCutOff). The caveat is normally isMeta, and
    // is listed in case a version writes it without the flag.
    internal static readonly IReadOnlyList<string> LocalCommandPrefixes =
        ["<command-name>", "<command-message>", "<local-command-stdout>", "<local-command-stderr>", "<local-command-caveat>"];

    // A usage limit's reset moment, from apiErrorParams.rate_limit_info.resetsAt or else quotaLimits.resetsAt (unix
    // seconds, see LastTurnError). An error that names none (an overloaded server, a lost connection) has no reset.
    internal static Maybe<DateTimeOffset> ResetsAtOf(JsonElement root) =>
        new[] { At(root, "apiErrorParams", "rate_limit_info", "resetsAt"), At(root, "quotaLimits", "resetsAt") }
            .Where(value => value is { ValueKind: JsonValueKind.Number })
            .Select(value => value!.Value.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null)
            .FirstOrDefault(at => at is not null) is { } found ? found : Maybe<DateTimeOffset>.None;

    // The entry's "timestamp", when it is a moment.
    internal static Maybe<DateTimeOffset> TimestampOf(JsonElement root) =>
        root.TryGetProperty("timestamp", out var value) && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : Maybe<DateTimeOffset>.None;

    // The element at the end of a chain of object properties, or null when any step is missing or not an object.
    internal static JsonElement? At(JsonElement root, params string[] names) =>
        names.Aggregate((JsonElement?)root, (at, name) =>
            at is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var next) ? next : null);

    // A top-level string property, or null when it is missing or not a string.
    static string? StringOf(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // An assistant entry's first text block: for an API error entry, the red line Claude Code printed.
    static string? TextOfAssistant(JsonElement root) =>
        At(root, "message", "content") is { ValueKind: JsonValueKind.Array } content
            ? content.EnumerateArray()
                .Where(b => b.ValueKind == JsonValueKind.Object && StringOf(b, "type") == "text")
                .Select(b => StringOf(b, "text"))
                .FirstOrDefault(text => text is not null)
            : null;

    internal static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // A user entry's text: the content itself when it is a string, else the first text block of the list. A list
    // with only tool_result blocks has no text and returns null (it is a reply waiting to be answered).
    static string? TextOf(JsonElement root) =>
        !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content)
            ? null
            : content.ValueKind switch
            {
                JsonValueKind.String => content.GetString(),
                JsonValueKind.Array => content.EnumerateArray()
                    .Where(b => b.ValueKind == JsonValueKind.Object
                        && b.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "text"
                        && b.TryGetProperty("text", out var x) && x.ValueKind == JsonValueKind.String)
                    .Select(b => b.GetProperty("text").GetString())
                    .FirstOrDefault(),
                _ => null,
            };
}

/// <summary>
/// The last turn of a session ended on an API error (ClaudeTranscript.LastTurnError). <paramref name="ResetsAt"/> is set
/// when the error was a usage limit: the moment the limit lifts.
/// </summary>
public sealed record TurnError(Maybe<DateTimeOffset> ResetsAt)
{
    /// <summary>When Claude Code wrote the error (the entry's timestamp), or none when the entry has none.</summary>
    public Maybe<DateTimeOffset> At { get; init; } = Maybe<DateTimeOffset>.None;

    /// <summary>
    /// A proof that the limit is gone does not count for this error (task e948b383, second review, finding A): a session
    /// woken on such a proof hit the limit with this same reset again, so the proof was wrong about this limit (one the
    /// probe's model does not share, say), and only the reset moment wakes it now. Set by the app, never read from a file.
    /// </summary>
    public bool IgnoreLift { get; init; }

    /// <summary>
    /// The error was Claude Code's "Login expired" ("error": "authentication_failed", task f106a9d2): the session waits for
    /// the login to work again, which only the usage probe's next good answer proves (ClaudeLogin).
    /// </summary>
    public bool Login { get; init; }

    /// <summary>The entry's "error" code (rate_limit, server_error, invalid_request, ...), empty when it has none.</summary>
    public string Code { get; init; } = "";

    /// <summary>The entry's "apiError" code (connection_failed, autocompact_thrashing, ...), empty when it has none.</summary>
    public string ApiError { get; init; } = "";

    /// <summary>The red line Claude Code printed for the error, empty when the entry has no text.</summary>
    public string Text { get; init; } = "";

    /// <summary>What kind of error this is, and so what Deskbar does about it (TurnErrorKinds).</summary>
    public TurnErrorKind Kind => TurnErrorKinds.Of(this);
}
