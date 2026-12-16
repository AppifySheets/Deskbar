using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT CLAUDE DID IN A SESSION, AS A CHAT: the user's messages, Claude's messages, and between two messages the run of
// steps (read a file, ran a command, edited a file) Claude took. A task's page shows the owner's comments today and
// nothing of Claude's own side; this is the model behind a chat that does (task: Claude's steps from the transcript).
//
// Deskbar never runs Claude for this. It only READS the session's transcript, the same .jsonl file ClaudeTranscript
// finds, and turns its lines into ChatItems. No WPF, no session start, nothing is ever written to the transcript.
//
// THE TRANSCRIPT, as measured on 2026-11-26 in this machine's own %USERPROFILE%\.claude\projects (structure only, no
// content kept; every test line here is made up):
//   * One JSON object per line, appended as it happens, never rewritten. Dozens of `type`s exist; a chat needs four:
//     "user", "assistant", "attachment" (only its queued_command kind) and "system" (only compact_boundary). All the
//     rest (cost-state, ai-title, last-prompt, mode, queue-operation, api-request*, data-flow-records, file-history-*,
//     pr-link, tools-used, session-owner and so on) is metadata and is ignored by name, never by guessing.
//   * ONE CONTENT BLOCK PER ASSISTANT LINE. A reply that thinks, says something and calls two tools is four lines
//     that share `message.id`, each with a single block of type "thinking", "text" or "tool_use". So a chat item
//     is built from lines, and two text lines of one message.id (Claude spoke, ran a tool, spoke again) stay two
//     messages while two adjacent text lines of the SAME id are joined.
//   * A THINKING BLOCK IS EMPTY, OR IT IS A NARRATION. Current models write `"thinking":""` (the reasoning is not kept),
//     except for a short line saying what Claude is about to do ("The round's 33 lines are mapped, checking precedents
//     next"), which the terminal prints as an ordinary line ending in "· summary". Measured on 2026-11-28 over every
//     transcript on this machine: 12,457 non-empty thinking blocks (Opus 5.5, Fable 5.1 and 5.2), 81 to about 400
//     characters, and every one of them carried the narration kind in its signature. So a non-empty thinking block is
//     shown as Claude's message, its own one (never joined to the text after it, as the terminal keeps them apart),
//     and an empty one is skipped (task daf3b1b2: "some messages are missing from the chat that are present in the
//     terminal"). The signature itself is not decoded: an undocumented format is no gate to hang a message on.
//   * A TOOL'S OUTCOME COMES LATER, as a "user" line whose content has a tool_result block carrying `tool_use_id` and,
//     when the tool failed, `is_error: true`. It is not a user message and never shown as one; it only marks a step
//     done or failed. Its `toolUseResult` sibling (the raw output) is never read: it is what makes lines huge.
//   * WHO WROTE A "user" LINE is `origin.kind`: "human" (a typed prompt, absent in older versions), "task-notification"
//     (a background task or subagent reporting back), "peer" (another session's message). Only human ones are the
//     owner's words. `isMeta:true` lines (skill bodies, hook feedback, image source notes, the local-command caveat)
//     and `isCompactSummary:true` (the summary /compact writes) are Claude Code talking to the model, not to the
//     owner. A human prompt's text blocks also carry injected blocks of Claude Code's own (a <browser_instruction>
//     block, <system-reminder> blocks, "[Image: source: ...]" notes); those are dropped from the text.
//   * A PROMPT TYPED WHILE CLAUDE WAS BUSY has no "user" line. It is an "attachment" line of attachment.type
//     "queued_command" with commandMode "prompt" and origin.kind "human", prompt a string or a list of text blocks.
//   * ANOTHER SESSION'S MESSAGE (SendMessage from a second Claude session) is origin.kind "peer" and its text is wrapped
//     in <cross-session-message from="..." from-name="<that session's title>" ...>body</cross-session-message>. It
//     comes in one of two shapes, never both for one message (measured 2026-11-28, 81 messages): a queued_command
//     attachment whose prompt IS the tag (the message arrived mid-turn), or an isMeta "user" line reading "Another
//     Claude session sent a message:\n<cross-session-message ...>...</cross-session-message>" and then a note of
//     Claude Code's own for the model. The terminal shows either as "Message from @<name>: body", so the chat shows
//     the body as a Peer message signed with the name. Other peer lines stay hidden: a subagent's hand-back is a peer
//     line too, but wrapped in <agent-message>, and it is Claude's own helper reporting, which the terminal folds away.
//   * A SUBAGENT'S OWN TURNS carry `isSidechain:true`. Current versions keep them in separate agent-<id>.jsonl files,
//     older ones wrote them into the parent's file. They are not the main chat, so they are skipped, with one
//     exception: a transcript whose ONLY chat content is sidechain (such a subagent file read on its own) shows that.
//   * /compact appends a system line subtype "compact_boundary" and then the isCompactSummary user line. The history
//     before the boundary stays in the file, so it is kept and a Compacted marker sits where the boundary was.
//   * An Esc interrupt is written as a user text "[Request interrupted by user]" (or "... for tool use"), which
//     becomes an Interrupted marker. A slash command's own lines (<command-name>..., <local-command-stdout>...) are
//     skipped, the same rule ClaudeTranscript.WasCutOff uses.
//
// WHAT IT COSTS. Parse and the reader parse every line they are given (JsonDocument over the line, no copying of the
// tool output), so CPU is linear in the bytes given. MEMORY IS NOT: only the last `maxItems` items (and the maps of
// their tool ids) are kept, trimmed in batches, so a 50 MB transcript never sits in memory as items. The reader goes
// further and, on its first read of a big file, reads only the last InitialTailBytes of it (8 MB, a few ms), so it is
// the cost of the tail, not of the file. A text is cut at MaxTextLength characters. A snapshot costs O(items + steps
// in the kept runs); with 200 items that is microseconds, so a caller may take one per poll.
public static class ClaudeChat
{
    /// <summary>How many items the chat keeps when the caller names no number.</summary>
    public const int DefaultMaxItems = 200;

    /// <summary>A message's text is cut here (with an ellipsis); a pasted log must not become a 2 MB string.</summary>
    public const int MaxTextLength = 20_000;

    /// <summary>A step's label is cut here (with an ellipsis).</summary>
    public const int MaxLabelLength = 60;

    /// <summary>
    /// The chat in a whole transcript's lines: at most the last <paramref name="maxItems"/> items, oldest first. Lines
    /// that are not JSON, not an object or not a chat line are skipped; this never throws for a bad line. For a file on
    /// disk that keeps growing use <see cref="ClaudeChatReader"/>, which reads only what is new.
    /// </summary>
    public static IReadOnlyList<ChatItem> Parse(IEnumerable<string> jsonLines, int maxItems = DefaultMaxItems)
    {
        var builder = new ChatBuilder(maxItems);
        foreach (var line in jsonLines) builder.Add(line);
        return builder.Snapshot();
    }

    /// <summary>The turn and the to-do list (ChatProgress) after a whole transcript's lines; the reader hands the same with each read.</summary>
    public static ChatProgress ProgressOf(IEnumerable<string> jsonLines)
    {
        var builder = new ChatBuilder(DefaultMaxItems);
        foreach (var line in jsonLines) builder.Add(line);
        return builder.Progress();
    }

    // ---- labels ----------------------------------------------------------------------------------------------------

    // The kind of a tool, from its name. A name this does not know is Other and its label is the name (never a guess),
    // so a new tool shows up as itself instead of being dropped. MCP tools (mcp__<server>__<tool>) are Other as well.
    internal static StepKind KindOf(string tool) => tool switch
    {
        "Read" or "NotebookRead" => StepKind.Read,
        "Edit" or "MultiEdit" or "NotebookEdit" => StepKind.Edit,
        "Write" => StepKind.Write,
        "Bash" or "PowerShell" or "BashOutput" or "KillShell" => StepKind.Run,
        "Grep" or "Glob" or "LS" or "ToolSearch" => StepKind.Search,
        "WebFetch" or "WebSearch" => StepKind.Web,
        "Agent" or "Task" => StepKind.Subagent,
        "TodoWrite" or "TaskCreate" or "TaskUpdate" or "TaskList" or "TaskGet" or "EnterPlanMode" or "ExitPlanMode" => StepKind.Plan,
        _ => StepKind.Other,
    };

    // A short label from the tool's input: the target without a verb ("Dock.cs", "dotnet test"), because the kind
    // already says what was done and the page writes "Read Dock.cs" itself. Whatever the input lacks, the label falls
    // back to the tool's name rather than to nothing.
    internal static string LabelOf(string tool, JsonElement input)
    {
        string? Str(string name) =>
            input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;

        var label = tool switch
        {
            "Read" or "Edit" or "Write" or "MultiEdit" => FileNameOf(Str("file_path")),
            "NotebookRead" or "NotebookEdit" => FileNameOf(Str("notebook_path")),
            "Bash" or "PowerShell" => CommandLabel(Str("command")),
            "Grep" or "Glob" => Str("pattern"),
            "LS" => FileNameOf(Str("path")),
            "ToolSearch" or "WebSearch" => Str("query"),
            "WebFetch" => Str("url") is { } url ? Regex.Replace(url, @"^[a-zA-Z][a-zA-Z0-9+.-]*://", "") : null,
            "Agent" or "Task" => Str("description") ?? Str("subagent_type"),
            "Monitor" => Str("description") ?? CommandLabel(Str("command")),
            "TaskCreate" => Str("subject"),
            "Skill" => Str("skill") is { } skill ? "Skill " + skill : null,
            _ => null,
        };
        return Shorten(Redact(label)) is { Length: > 0 } text ? text : tool;
    }

    // WHETHER A TOOL USE IS DESKBAR HOUSEKEEPING: a shell command that is a call of Deskbar's own shim (`deskbar.cmd task
    // status-line ...`, `task comment`, `task ask`, `task join`, in any path form: `"$APPDATA/Deskbar/deskbar.cmd" task ...`,
    // `& "C:\x\deskbar.cmd" task ...`). A task session makes dozens of them: they report to the board (whose own lines and
    // comments already show the result), so listing them under "N steps" is noise (the owner's ruling for the Inbox steps,
    // 2026-11-26).
    //
    // THE RULE (tester finding M4): a command whose ONLY real program is deskbar.cmd (or deskbar) with `task` as its verb.
    // The shim may stand anywhere in the command, so the forms Claude really writes all count: first or after a pipe, `&`,
    // `;` or `&&`; quoted, with a path that has spaces, with forward or back slashes, as `$env:APPDATA\Deskbar\deskbar.cmd`,
    // `$APPDATA/Deskbar/deskbar.cmd`, `%APPDATA%\...` or a full path; fed by `echo x |`, `printf ... |`, `cat <<'EOF' |`, a
    // `$text | &` pipe or a here-string `@' ... '@ | &`; with a heredoc body or a redirection after it. What else may stand
    // in the command: only words that run nothing of their own (echo, printf, cat, type, Write-Output, Write-Host,
    // Get-Content, cd, Set-Location, a `$variable = ...`, a bare quoted string). One other program (`git log; deskbar.cmd task
    // done`) makes it an ordinary step, which is shown as ever. The reader still reports a housekeeping step, flagged, so
    // nothing is lost here; ClaudeChatStream drops it.
    internal static bool IsHousekeeping(string tool, JsonElement input) =>
        tool is "Bash" or "PowerShell"
        && input.ValueKind == JsonValueKind.Object && input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
        && command.GetString() is { } text
        && OnlyDeskbarCalls(text);

    static bool OnlyDeskbarCalls(string command)
    {
        // Bodies first: a here-string's or heredoc's text is data (it may even mention deskbar.cmd), never a program.
        var text = HereStringBody.Replace(command, " ");
        // The rest of the heredoc's own line (`| deskbar.cmd task ...`) stays: it is the command.
        text = HeredocBody.Replace(text, "$3 ");
        // The shim, followed by its verb `task`, becomes one word; then quoted strings are data too, and so are redirections.
        text = ShimBeforeTask.Replace(text, "DESKBARCALL");
        text = QuotedString.Replace(text, "Q");
        text = Redirection.Replace(text, " ");
        var calls = 0;
        foreach (var segment in CommandBreak.Split(text).Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            var program = segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            if (program == "DESKBARCALL") calls++;
            else if (!RunsNothing(program)) return false;
        }
        return calls > 0;
    }

    static bool RunsNothing(string program) =>
        program is "Q" or "(" or ")" or "{" or "}" or "@" || program.StartsWith('$')
        || NoProgram.Contains(program);

    static readonly HashSet<string> NoProgram = new(StringComparer.OrdinalIgnoreCase)
    {
        "echo", "printf", "cat", "type", "write-output", "write-host", "get-content", "cd", "set-location", "pushd", "popd", "export", "set", "true",
    };

    // Bodies of PowerShell here-strings and shell heredocs, which are data and never a command (OnlyDeskbarCalls).
    static readonly Regex HereStringBody = new(@"@'[\s\S]*?'@|@""[\s\S]*?""@", RegexOptions.Compiled);
    static readonly Regex HeredocBody = new(@"<<-?\s*([""']?)(\w+)\1([^\n]*)\n(?:[^\n]*\n)*?[ \t]*\2[ \t]*(?:\r?\n|$)", RegexOptions.Compiled);
    static readonly Regex ShimBeforeTask = new(
        @"(?<![\w.-])(?:""(?:[^""]*[\\/])?deskbar(?:\.cmd)?""|'(?:[^']*[\\/])?deskbar(?:\.cmd)?'|(?:[^\s""'|&;]*[\\/])?deskbar(?:\.cmd)?)(?=\s+task\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex QuotedString = new(@"""[^""]*""|'[^']*'", RegexOptions.Compiled);
    static readonly Regex Redirection = new(@"\d*>&\d+|\d*>>?\s*[^\s|;&]+|<\s*[^\s|;&<]+", RegexOptions.Compiled);
    static readonly Regex CommandBreak = new(@"[|;&\r\n]+", RegexOptions.Compiled);

    // SECRETS NEVER REACH THE PAGE. A step's label is a piece of a command line or a URL, and a command line can hold a
    // credential (`curl -H "Authorization: Bearer ..."`, `--token=...`, `gh api ... -f password=...`). The label is
    // redacted BEFORE it is cut to 60 characters, so a secret that straddles the cut is not shown in part. What goes:
    //   * the value of an Authorization header, to the end of its line or its closing quote;
    //   * the token after the word Bearer or Basic;
    //   * the value of any NAME that holds a secret word (token, key, secret, password, passwd, pwd, credential, auth),
    //     written `NAME=value`, `NAME = value`, `NAME: value`, `"NAME": "value"` (JSON) or `--NAME=value`, also behind
    //     `$env:` and as a header such as `X-Api-Key: value`;
    //   * the word after `--password`, `--token`, `--secret`, `--api-key`, `-p` or `-P` and after `setx NAME`, the part after
    //     the colon of `-u user:pass`, and the password of `scheme://user:pass@host` (tester finding M1, 2026-11-26);
    //   * a long run of hex (32 or more) or of base64 characters (32 or more with a digit and a letter in it), which is
    //     what a pasted key or hash-like token looks like. A path stays readable because `.` and `\` end a run.
    // The label shows `***` where a value was. This is a filter, not a guarantee: a secret written as a bare word of
    // fewer than 32 characters, with no keyword before it, cannot be told from any other word.
    internal static string? Redact(string? label)
    {
        if (string.IsNullOrEmpty(label)) return label;
        var text = Authorization.Replace(label, "$1***");
        text = BearerToken.Replace(text, "$1***");
        text = UserInfo.Replace(text, "$1***");
        text = BasicAuthFlag.Replace(text, "$1***");
        text = SecretOption.Replace(text, "$1***");
        text = SetxValue.Replace(text, "$1***");
        text = NamedValue.Replace(text, "$1***");
        text = HexRun.Replace(text, "***");
        return Base64Run.Replace(text, match => match.Value.Any(char.IsDigit) && match.Value.Any(char.IsLetter) ? "***" : match.Value);
    }

    // The words that make a name a secret's. Also found inside longer names (Authorization, X-Api-Key, API_TOKEN, DB_PASSWORD,
    // client_secret, even "author"): masking a little too much is fine, too little is not.
    const string SecretWords = "(?:token|key|secret|password|passwd|pwd|credential|auth)";

    static readonly Regex Authorization = new(@"(?i)(authorization\s*[:=]\s*[""']?)[^\r\n""']+", RegexOptions.Compiled);
    static readonly Regex BearerToken = new(@"(?i)\b((?:bearer|basic)\s+)[^\s""']+", RegexOptions.Compiled);

    // NAME=value, NAME = value, NAME: value, "NAME": "value", $env:NAME = value, X-Api-Key: value, --token=value: a name that
    // holds a secret word, a `=` or `:` (spaces allowed on both sides, a closing quote allowed before it), then the value,
    // quoted (it may hold spaces) or one bare word.
    static readonly Regex NamedValue = new(@"(?i)(\b[\w-]*" + SecretWords + @"[\w-]*[""']?\s*[=:]\s*)(?:""[^""]*""|'[^']*'|[^\s&""',}]+)", RegexOptions.Compiled);

    // --password x, --token x, --secret x, --api-key x, -p x, -P x: the word after the option, unless that is an option too.
    // `-p` also masks the harmless word of `mkdir -p dir`, which is the price of not missing `mysql -p secret`.
    static readonly Regex SecretOption = new(
        @"(?i)(?<![\w-])((?:--(?:password|passwd|pwd|pass|token|access-token|secret|api-key|apikey|key|credential|auth)|-p)\s+)(?!-)(?:""[^""]*""|'[^']*'|[^\s""']+)",
        RegexOptions.Compiled);

    // setx NAME value: the value of a secret-named variable.
    static readonly Regex SetxValue = new(@"(?i)(\bsetx\s+[\w-]*" + SecretWords + @"[\w-]*\s+)(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled);

    // -u user:pass and --user user:pass (curl and friends): the part after the colon.
    static readonly Regex BasicAuthFlag = new(@"(?i)(?<![\w-])((?:-u|--user)\s+[""']?[^\s:""']+:)[^\s""']*", RegexOptions.Compiled);

    // The password of user:pass@host in any URL, with or without its scheme (a WebFetch label has the scheme cut off).
    static readonly Regex UserInfo = new(@"((?:[a-zA-Z][a-zA-Z0-9+.-]*://)?[^\s:/@""']+:)[^\s@/""']+(?=@)", RegexOptions.Compiled);
    static readonly Regex HexRun = new(@"\b[0-9a-fA-F]{32,}\b", RegexOptions.Compiled);
    static readonly Regex Base64Run = new(@"[A-Za-z0-9+_-]{32,}", RegexOptions.Compiled);

    // The file's own name: everything after the last / or \, so the folder (a path on this PC, usually long and
    // private) never reaches the page. Both separators are handled by hand because the path in a transcript is the
    // one Claude was given, whatever the machine running the parser thinks a separator is.
    static string? FileNameOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.TrimEnd('/', '\\');
        var name = trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length > 0 ? name : trimmed;
    }

    // A shell command's first words: its first non-empty line with a leading `cd <folder> && ` or `cd <folder>; ` taken
    // off (Claude starts many commands that way, and the label would otherwise be a folder path), whitespace collapsed.
    static string? CommandLabel(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var first = command.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        first = LeadingCd.Replace(first, "");
        return first.Length > 0 ? first : command.Trim();
    }

    static readonly Regex LeadingCd = new(@"^cd\s+(?:""[^""]*""|'[^']*'|\S+)\s*(?:&&|;)\s*", RegexOptions.Compiled);

    static string? Shorten(string? text)
    {
        if (text is null) return null;
        var one = Regex.Replace(text, @"\s+", " ").Trim();
        return one.Length <= MaxLabelLength ? one : one[..(MaxLabelLength - 1)] + "…";
    }

    // ---- the builder -----------------------------------------------------------------------------------------------

    // Turns lines into items, one at a time, so Parse (all lines at once) and ClaudeChatReader (a few lines per poll)
    // share every rule. It holds two lanes, the main chat and the sidechain, and Snapshot picks the main one unless it
    // is empty (see the file's comment on sidechains).
    internal sealed class ChatBuilder(int maxItems)
    {
        readonly Lane main = new(maxItems), side = new(maxItems);

        public void Add(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            // A keep-warm round's lines are not the session's last turn (KeepWarm.WithoutRounds, which LastTurnId reads
            // through): from the round's prompt up to the next real prompt, lastTurn is left alone, so a stop recorded
            // before a round still matches after it (ChatProgress.LastTurn, task 1d876eae).
            if (KeepWarm.IsRoundPrompt(line)) inRound = true;
            else if (inRound && KeepWarm.IsUserPrompt(line)) inRound = false;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return;
                var lane = ClaudeTranscript.IsTrue(root, "isSidechain") ? side : main;
                // The last entry the cut-off rule would read, by its id (ChatProgress.LastTurn, task 1d876eae).
                if (!inRound && ClaudeTranscript.TurnIdOf(root) is { } turnId) lastTurn = turnId;
                var startsBefore = main.TurnStarts;
                switch (type.GetString())
                {
                    case "assistant": AddAssistant(lane, root); break;
                    case "user": AddUser(lane, root); break;
                    case "attachment": AddQueued(lane, root); AddSessionStart(lane, root); break;
                    case "system" when Str(root, "subtype") == "compact_boundary":
                        lane.EndRound();
                        lane.AddItem(new ChatMarker(IdOf(root, lane), ChatMarkerKind.Compacted, ClaudeTranscript.TimestampOf(root)));
                        break;
                    // The end of a turn, with how many background subagents Claude Code still waits on (see Lane.TurnEnded).
                    case "system" when Str(root, "subtype") == "turn_duration":
                        lane.TurnEnded(Int(root, "pendingBackgroundAgentCount") ?? 0, ClaudeTranscript.TimestampOf(root));
                        break;
                    // A background job's report as it ARRIVES (task de58043b): Claude Code queues it here at once and writes
                    // it as a prompt only when Claude takes it, which may be a turn later. Only "enqueue" carries the text.
                    case "queue-operation" when Str(root, "operation") == "enqueue":
                        lane.Notified(Str(root, "content"), ClaudeTranscript.TimestampOf(root));
                        break;
                    // The session's permission mode (task 423db406): Claude Code writes {"type":"permission-mode",
                    // "permissionMode":"auto"} at the start and end of each turn (measured 2026-12-06, 2.1.337; no
                    // timestamp, no sidechain flag). The session's, not a lane's: the last one read is the mode.
                    case "permission-mode":
                        SessionModes.FromSetting(Str(root, "permissionMode")).Tap(found => mode = found);
                        break;
                }
                // A line that started a new turn is past any stop, even one the cut-off rule skips (another session's isMeta
                // message, a Stop hook's nudge): it moves lastTurn, so ClaudeChatSource.Stopped lets the new turn show.
                if (!inRound && main.TurnStarts != startsBefore)
                    lastTurn = Str(root, "uuid") ?? lastTurn;
                if (!ClaudeTranscript.IsTrue(root, "isSidechain") && DeliveredComment(type.GetString(), root) is { } delivered
                    && ClaudeTranscript.TimestampOf(root).TryGetValue(out var takenAt))
                {
                    taken.Add(new CommentTake(takenAt, CommentTake.Normalized(delivered)));
                    if (taken.Count > MaxTaken * 2) taken.RemoveRange(0, taken.Count - MaxTaken);
                }
            }
            catch (JsonException)
            {
                // A line that does not parse is skipped, as ClaudeTranscript does: the last line of a file being
                // written may be cut, and a bad line in the middle must not hide the rest of the chat.
            }
        }

        public IReadOnlyList<ChatItem> Snapshot() => Shown.Snapshot();

        /// <summary>Whether Claude is in a turn, since when, its tokens and its to-do list (ChatProgress), from the lane Snapshot shows.</summary>
        public ChatProgress Progress() => Shown.Progress() with
        {
            Mode = mode,
            LastTurn = lastTurn ?? Maybe<string>.None,
            CommentsTaken = taken.Skip(Math.Max(0, taken.Count - MaxTaken)).ToList(),
        };

        // WHEN A COMMENT REACHED THE SESSION (Deskbar task 9c1884f5). The task's chat places a comment Claude read later than
        // it was posted at the moment Claude got it (TasksWindow.StreamAt), so Claude's answer comes after it. The board's
        // Read mark is not that moment for a session on another PC: HostedStarts.ReadOnServer marks it only once a later
        // poll of the server's rows finds its inbox empty, and at least 15 seconds after it was sent. On 2026-12-16 a reply
        // written 6 seconds after the wake sorted ABOVE the question it answered, and the chat looked stuck with nothing
        // under the question. The transcript has the real moment, on any PC: the line that hands the comment over.
        // Measured that day in this PC's transcripts, every delivery's line carries the comment's opening
        // (SessionBriefing.CarriesComment): a Stop hook's wake is a "user" line of origin task-notification, a resume's
        // prompt a human "user" line, a mid-turn delivery a PostToolUse hook_additional_context attachment, and a message
        // queued during a turn a queued_command attachment. A tool's result that merely PRINTS the words (a grep over these
        // sources) is a "user" line too, and is not counted; nor is hook_success, the same hook's copy of the context, nor a
        // compaction's summary, which quotes earlier comments word for word (review of the branch, finding 3).
        // The line's TEXT is kept with its time: the page matches a comment to the delivery that holds its words
        // (CommentTake.TakenAt), never by time alone, since another comment's delivery, or another subtask's on a batch's
        // session, can fall in the same seconds (finding 2).
        static string? DeliveredComment(string? type, JsonElement root) =>
            (type switch
            {
                "user" when !ClaudeTranscript.IsTrue(root, "isCompactSummary")
                            && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                            && message.TryGetProperty("content", out var content) && !OnlyToolResults(content) => PromptText(content),
                "attachment" when root.TryGetProperty("attachment", out var attachment) && attachment.ValueKind == JsonValueKind.Object
                                  && Str(attachment, "type") is "hook_additional_context" or "queued_command" => AttachmentText(attachment),
                _ => null,
            }) is { } text && SessionBriefing.CarriesComment(text) ? text : null;

        // An attachment's words: a hook's added context ("content", a string or a list of strings) or a queued prompt
        // ("prompt", a string or text blocks).
        static string? AttachmentText(JsonElement attachment) =>
            attachment.TryGetProperty("prompt", out var prompt) ? PromptText(prompt)
            : attachment.TryGetProperty("content", out var content)
                ? content.ValueKind switch
                {
                    JsonValueKind.String => content.GetString(),
                    JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                        .Select(part => part.ValueKind == JsonValueKind.String ? part.GetString()
                            : part.ValueKind == JsonValueKind.Object ? Str(part, "text") : null)
                        .Where(part => part is not null)),
                    _ => null,
                }
                : null;

        // The deliveries that reached the session, oldest first (see DeliveredComment). The newest MaxTaken are kept: the
        // chat shows its latest comments, and one older than all of these falls back to its Read mark, as before.
        readonly List<CommentTake> taken = [];
        const int MaxTaken = 100;

        // The id of the main conversation's last user or assistant entry, as ClaudeTranscript.LastTurnId names it (see
        // ChatProgress.LastTurn); null before one.
        string? lastTurn;

        // Whether the lines being read belong to a keep-warm round (see Add).
        bool inRound;

        // The last permission mode the transcript named, none before one (see the "permission-mode" case).
        Maybe<SessionMode> mode;

        Lane Shown => main.Count > 0 || side.Count == 0 ? main : side;

        static void AddAssistant(Lane lane, JsonElement root)
        {
            if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return;
            var isError = ClaudeTranscript.IsTrue(root, "isApiErrorMessage");
            // "<synthetic>" is the model name Claude Code gives text it made up itself ("No response requested.").
            // An API error uses it too, and that one is worth showing: it says why the session stopped.
            var at = ClaudeTranscript.TimestampOf(root);
            // Claude Code writes such a line IN PLACE of a reply (measured 2026-11-30: "You've hit your 5-hour limit",
            // "No response requested."), so the turn is over even though the line itself is not drawn.
            if (!isError && Str(message, "model") == "<synthetic>")
            {
                lane.EndTurn(at);
                return;
            }
            var messageId = Str(message, "id");
            if (!message.TryGetProperty("content", out var content)) return;
            if (content.ValueKind == JsonValueKind.String)
            {
                lane.AddClaudeText(IdOf(root, lane), messageId, content.GetString(), isError, at);
                return;
            }
            if (content.ValueKind != JsonValueKind.Array) return;
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                switch (Str(block, "type"))
                {
                    case "text":
                        lane.AddClaudeText(IdOf(root, lane), messageId, Str(block, "text"), isError, at);
                        break;
                    // A narration (see the file's comment): its own message, so no message id to join it by. An empty
                    // thinking block (the usual case) is dropped inside AddClaudeText.
                    case "thinking" when Str(block, "thinking") is { } thought && IsNarration(thought):
                        lane.AddClaudeText(IdOf(root, lane), null, thought, false, at);
                        break;
                    case "tool_use" when Str(block, "name") is { Length: > 0 } name:
                        var input = block.TryGetProperty("input", out var i) ? i : default;
                        var stepId = Str(block, "id") ?? IdOf(root, lane);
                        var added = lane.AddStep(stepId, KindOf(name), LabelOf(name, input), at, IsHousekeeping(name, input), name,
                            ChatStepResults.DetailOf(name, input, Str(root, "cwd")));
                        lane.PlanStep(name, stepId, input);
                        // A message to a subagent that has finished starts it again (Lane.Messaged); a copy of an old message
                        // (a step already kept) starts nothing.
                        if (added && name == "SendMessage" && input.ValueKind == JsonValueKind.Object && Str(input, "to") is { } to) lane.Messaged(to, at);
                        break;
                }
            }

            // THE TURN (task e89c5fa8): what Claude has spent on it so far, and whether this line ends it. Claude Code writes
            // `stop_reason` on an assistant line: "tool_use" while Claude goes on to a tool, "end_turn" on the line that ends
            // the turn (measured 2026-11-30: every turn's last line), null on a line written before the reply's end was
            // known. An API error ends the turn too: it is why the session stopped.
            if (message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
                && usage.TryGetProperty("output_tokens", out var output) && output.ValueKind == JsonValueKind.Number && output.TryGetInt64(out var tokens))
                lane.Spent(messageId, tokens);
            if (isError || Str(message, "stop_reason") is "end_turn" or "stop_sequence" or "refusal") lane.EndTurn(at);
            // Whether the API answers this session (task c068d020): a usage-limit error (one naming its reset) says it does
            // not; a real reply, or an error of another kind, says it does. The Lane's "held by the usage limit" section has why.
            if (isError && ClaudeTranscript.ResetsAtOf(root).HasValue) lane.LimitStopped(at);
            else lane.Answered(at);
        }

        static void AddUser(Lane lane, JsonElement root)
        {
            if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return;
            if (!message.TryGetProperty("content", out var content)) return;

            // A tool's outcome: mark its step, whoever wrote the rest of the line, with what it showed (ChatStepResults). The
            // line's toolUseResult is that one result's structured copy, so it is read only when the line has one result.
            // Claude always goes on after a result, so the turn is under way (also when the reader began mid-turn).
            if (content.ValueKind == JsonValueKind.Array)
            {
                var results = content.EnumerateArray()
                    .Where(block => block.ValueKind == JsonValueKind.Object && Str(block, "type") == "tool_result" && Str(block, "tool_use_id") is not null)
                    .ToList();
                var structured = results.Count == 1 && root.TryGetProperty("toolUseResult", out var r) ? r : default;
                foreach (var block in results)
                {
                    var toolId = Str(block, "tool_use_id")!;
                    var failed = ClaudeTranscript.IsTrue(block, "is_error");
                    if (lane.ToolOf(toolId) is not { } tool) continue;
                    lane.Finish(toolId, failed, ChatStepResults.OutcomeOf(tool, block, structured, failed));
                    // A launch into the background (a subagent, a command, a Monitor) ends its step at once but goes on
                    // working: the lane keeps it as running until its report comes (task de58043b).
                    if (!failed) lane.Launched(toolId, tool, structured, ClaudeTranscript.TimestampOf(root));
                    // A job Claude stopped itself: TaskStop (or the older KillShell / KillBash) names it in its result, and
                    // Claude Code writes no report for it (the review measured 348 of 349 stopped commands without one).
                    if (!failed && tool is "TaskStop" or "KillShell" or "KillBash" && structured.ValueKind == JsonValueKind.Object
                        && (Str(structured, "task_id") ?? Str(structured, "shell_id")) is { Length: > 0 } stopped)
                        lane.Stopped(stopped, ClaudeTranscript.TimestampOf(root));
                    if (tool == "TaskCreate" && structured.ValueKind == JsonValueKind.Object && structured.TryGetProperty("task", out var task))
                        lane.PlanCreated(toolId, Str(task, "id"));
                }
                if (results.Count > 0) lane.StartTurn(ClaudeTranscript.TimestampOf(root));
            }

            // A KEEP-WARM ROUND (task 86b48f4a, the round itself task c7626c04): Deskbar's prompt asking for the single
            // word OK, delivered by a waiter (a task-notification line wrapping the Stop hook's text) or by a resume (a
            // human prompt). It becomes one small KeptWarm marker, and Claude's "OK" after it is swallowed (Lane.InRound),
            // so the chat no longer fills with OK bubbles every fifty minutes. Taken before every origin rule, because the
            // two shapes have different origins. A prompt that carries other work too is not a round (OnlyKeepWarm), and
            // only the two exact shapes count (IsRound): a prompt that merely QUOTES the message is the owner's words.
            var origin = root.TryGetProperty("origin", out var o) ? o : default;
            // A background job's report taken as a prompt (its copy in the queue may have been read already; Notified
            // ends a job once). Only the report shape counts, never words that merely mention one.
            lane.Notified(PromptText(content), ClaudeTranscript.TimestampOf(root));
            if (IsRound(root, origin, content))
            {
                lane.AddRound(IdOf(root, lane), ClaudeTranscript.TimestampOf(root));
                lane.StartTurn(ClaudeTranscript.TimestampOf(root));
                return;
            }

            // Any other prompt (the owner, another session, a task-notification) ends a round; a tool's result and
            // Claude Code's own isMeta notes do not, as they are part of the turn and not a new one. Two isMeta kinds do
            // start a new turn and so end it too: another session's message (written isMeta, see the file's comment) and
            // a Stop hook's feedback (a nudge that blocked the stop, should one ever reach a round's turn).
            var meta = ClaudeTranscript.IsTrue(root, "isMeta");
            if ((!meta && !OnlyToolResults(content)) || IsPeer(origin) || (meta && PromptText(content)?.Contains("Stop hook", StringComparison.Ordinal) == true))
            {
                lane.EndRound();
                // The same lines start a turn (task e89c5fa8), except those that are not work for Claude: an Esc, which
                // ENDS the turn; a slash command's own lines (/compact, /model ...) and a compaction's summary, which no
                // reply follows when the owner compacts by hand; and an isMeta line that only MENTIONS a Stop hook (a
                // skill's text, a system reminder), since a real nudge always opens with "Stop hook feedback:" (measured
                // 2026-11-30 on this machine's transcripts).
                var words = PromptText(content)?.TrimStart() ?? "";
                var at = ClaudeTranscript.TimestampOf(root);
                if (words.StartsWith("[Request interrupted by user", StringComparison.Ordinal)) lane.EndTurn(at);
                else if (!ClaudeTranscript.IsTrue(root, "isCompactSummary")
                         && !ClaudeTranscript.LocalCommandPrefixes.Any(p => words.StartsWith(p, StringComparison.Ordinal))
                         && (!meta || IsPeer(origin) || words.StartsWith("Stop hook feedback:", StringComparison.Ordinal)))
                    lane.StartTurn(at);
            }
            // Another session's message is written isMeta (see the file's comment), so it is taken before that rule.
            if (IsPeer(origin))
            {
                AddPeerText(lane, IdOf(root, lane), content, ClaudeTranscript.TimestampOf(root));
                return;
            }
            if (ClaudeTranscript.IsTrue(root, "isMeta") || ClaudeTranscript.IsTrue(root, "isCompactSummary")) return;
            if (!IsHuman(origin)) return;
            AddHumanText(lane, IdOf(root, lane), content, ClaudeTranscript.TimestampOf(root));
        }

        // A keep-warm round's prompt, in one of the two shapes Deskbar writes it and no other (the review of task 86b48f4a:
        // matching the opening anywhere hid a prompt that quoted it, or a background task's report that printed it):
        //   * resumed: a human prompt (origin human or absent) whose own words, Claude Code's injected blocks taken off,
        //     START with the opening;
        //   * handed over by a waiter: a task-notification line that is Deskbar's wake (its <summary> is the waiter's label,
        //     WakeEcho.IsWakeSummary) and
        //     carries the Stop hook's text with the opening right after its prefix (the measured shape, 2026-11-29).
        // Never isMeta, a compaction's summary or another session's message. Either way the words must be the round
        // alone (SessionBriefing.OnlyKeepWarm), as a round joined by a comment is work.
        static bool IsRound(JsonElement root, JsonElement origin, JsonElement content)
        {
            if (ClaudeTranscript.IsTrue(root, "isMeta") || ClaudeTranscript.IsTrue(root, "isCompactSummary") || IsPeer(origin)) return false;
            if (PromptText(content) is not { } text || !SessionBriefing.OnlyKeepWarm(text)) return false;
            return IsHuman(origin)
                ? InjectedBlock.Replace(text, "").TrimStart().StartsWith(SessionBriefing.KeepWarmOpening, StringComparison.Ordinal)
                : Str(origin, "kind") == "task-notification"
                    && text.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal)
                    // The label changed in task 0a2ec478; a waiter started before it, and older transcripts, carry the old one.
                    && WakeEcho.IsWakeSummary(text)
                    && text.Contains(StopHookPrefix + SessionBriefing.KeepWarmOpening, StringComparison.Ordinal);
        }

        // How Claude Code words a Stop hook's blocking reason when it hands it to the model (measured 2026-11-29).
        const string StopHookPrefix = "Stop hook blocking error from command \"Stop\": ";

        // A user line's words: the string, or its text blocks joined. Null when it has none (only tool results, images).
        static string? PromptText(JsonElement content) =>
            content.ValueKind switch
            {
                JsonValueKind.String => content.GetString(),
                JsonValueKind.Array => content.EnumerateArray()
                    .Where(block => block.ValueKind == JsonValueKind.Object && Str(block, "type") == "text")
                    .Select(block => Str(block, "text"))
                    .Where(text => text is not null)
                    .ToList() is { Count: > 0 } texts ? string.Join("\n", texts) : null,
                _ => null,
            };

        // A user line that only carries tool results: the outcome of a step, not a new prompt.
        static bool OnlyToolResults(JsonElement content) =>
            content.ValueKind == JsonValueKind.Array
            && content.EnumerateArray().Any()
            && content.EnumerateArray().All(block => block.ValueKind == JsonValueKind.Object && Str(block, "type") == "tool_result");

        // A prompt typed while Claude was busy, or another session's message that arrived mid-turn (see the file's
        // comment): the only trace of either is the queued_command.
        static void AddQueued(Lane lane, JsonElement root)
        {
            if (!root.TryGetProperty("attachment", out var attachment) || attachment.ValueKind != JsonValueKind.Object) return;
            if (Str(attachment, "type") != "queued_command" || !attachment.TryGetProperty("prompt", out var prompt)) return;
            // A background job's report queued for Claude has commandMode "task-notification", not "prompt" (the review of
            // task de58043b measured 984 of 984), and for many jobs it is the ONLY copy written (no queue-operation line,
            // no user line), so it is read before the prompt-only rule below.
            lane.Notified(PromptText(prompt), ClaudeTranscript.TimestampOf(root));
            if (Str(attachment, "commandMode") != "prompt") return;
            var origin = attachment.TryGetProperty("origin", out var o) ? o : default;
            // A queued prompt is a new turn's words, so a keep-warm round (were one ever under way) is over.
            if (IsPeer(origin) || IsHuman(origin))
            {
                lane.EndRound();
                lane.StartTurn(ClaudeTranscript.TimestampOf(root));
            }
            if (IsPeer(origin)) AddPeerText(lane, IdOf(root, lane), prompt, ClaudeTranscript.TimestampOf(root));
            else if (IsHuman(origin)) AddHumanText(lane, IdOf(root, lane), prompt, ClaudeTranscript.TimestampOf(root));
        }

        // A NEW PROCESS ON THIS TRANSCRIPT (task de58043b): Claude Code runs the SessionStart hooks and writes their outcome as
        // an attachment of type hook_success named "SessionStart:<source>" (measured 2026-12-01 on this machine: startup,
        // resume, fork, compact, clear). On startup, resume and fork the process is new, so nothing the old one ran in the
        // background still runs. A compaction keeps the process, and /clear goes on in a new file. Deskbar's own SessionStart
        // hook is installed for every task session, so the line is there whenever a task's session (re)starts.
        static void AddSessionStart(Lane lane, JsonElement root)
        {
            if (!root.TryGetProperty("attachment", out var attachment) || attachment.ValueKind != JsonValueKind.Object) return;
            if (Str(attachment, "type") == "hook_success" && Str(attachment, "hookName") is "SessionStart:startup" or "SessionStart:resume" or "SessionStart:fork")
                lane.ProcessStarted(ClaudeTranscript.TimestampOf(root));
        }

        static int? Int(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

        // origin absent (older versions, and every human prompt before origin existed) or kind "human".
        static bool IsHuman(JsonElement origin) =>
            origin.ValueKind != JsonValueKind.Object || Str(origin, "kind") is null or "human";

        // Another session, not a subagent of this one: every hand-back measured (2,785 of them) carried `handback` or
        // `senderTaskId` in its origin, and no cross-session message did (863).
        static bool IsPeer(JsonElement origin) =>
            origin.ValueKind == JsonValueKind.Object && Str(origin, "kind") == "peer"
            && !origin.TryGetProperty("handback", out _) && !origin.TryGetProperty("senderTaskId", out _);

        // A narration's shape: one short paragraph. Real reasoning, which an older model or another Claude Code version
        // may keep in the block, runs to paragraphs; the terminal folds that away, so the chat does too. The longest
        // narration measured was 641 characters.
        static bool IsNarration(string thought) =>
            thought.Trim() is { Length: > 0 and <= 1000 } one && !one.Contains("\n\n", StringComparison.Ordinal) && !one.Contains("\r\n\r\n", StringComparison.Ordinal);

        // Another session's message: the body of its <cross-session-message> tag, signed with the sender's from-name. A
        // peer line without that tag (a subagent's <agent-message> hand-back, an older wording) is not shown.
        static void AddPeerText(Lane lane, string id, JsonElement content, Maybe<DateTimeOffset> at)
        {
            var raw = content.ValueKind switch
            {
                JsonValueKind.String => content.GetString(),
                JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                    .Where(block => block.ValueKind == JsonValueKind.Object && Str(block, "type") == "text")
                    .Select(block => Str(block, "text"))),
                _ => null,
            };
            if (raw is null || CrossSession.Match(raw) is not { Success: true } match) return;
            var body = match.Groups["body"].Value.Trim();
            if (body.Length == 0) return;
            var name = FromName.Match(match.Groups["attrs"].Value) is { Success: true } named ? named.Groups["name"].Value.Trim() : "";
            lane.AddPeerText(id, name, body, at);
        }

        // The tag opens the text (after Claude Code's "Another Claude session sent a message:" lead in the user-line shape),
        // so a tag merely quoted inside some other text is not taken for a message. It runs to its closing tag, or to the
        // end of a cut text. Whatever Claude Code writes after the closing tag (a note to the model about trusting peers)
        // is outside the body and so never shown.
        static readonly Regex CrossSession = new(
            @"\A\s*(?:Another Claude session sent a message:\s*)?<cross-session-message(?<attrs>[^>]*)>(?<body>.*?)(?:</cross-session-message>|\z)",
            RegexOptions.Singleline | RegexOptions.Compiled);

        static readonly Regex FromName = new(@"\bfrom-name=""(?<name>[^""]*)""", RegexOptions.Compiled);

        static void AddHumanText(Lane lane, string id, JsonElement content, Maybe<DateTimeOffset> at)
        {
            var texts = new List<string>();
            var images = 0;
            var interrupted = false;
            void Take(string? raw)
            {
                if (raw is null) return;
                if (raw.StartsWith("[Request interrupted by user", StringComparison.Ordinal)) { interrupted = true; return; }
                var text = InjectedBlock.Replace(raw, "").Trim();
                if (text.Length == 0 || NotAPrompt.Any(p => text.StartsWith(p, StringComparison.Ordinal))) return;
                texts.Add(text);
            }

            switch (content.ValueKind)
            {
                case JsonValueKind.String:
                    Take(content.GetString());
                    break;
                case JsonValueKind.Array:
                    foreach (var block in content.EnumerateArray())
                        switch (block.ValueKind == JsonValueKind.Object ? Str(block, "type") : null)
                        {
                            case "text": Take(Str(block, "text")); break;
                            case "image": images++; break;
                        }
                    break;
            }

            if (interrupted && texts.Count == 0) lane.AddItem(new ChatMarker(id, ChatMarkerKind.Interrupted, at));
            else if (texts.Count > 0 || images > 0) lane.AddUserText(id, string.Join("\n\n", texts), images, at);
        }

        // Claude Code's own blocks inside a prompt's text: <system-reminder>..</system-reminder>, the Chrome tool's
        // <browser_instruction>..</browser_instruction>, and the "[Image: source: path]" note it adds after a pasted
        // image. The owner did not write them. The browser block runs to its closing tag, or to the end of the text.
        static readonly Regex InjectedBlock = new(
            @"<system-reminder>.*?</system-reminder>|<browser_instruction>.*?(?:</browser_instruction>|$)|^\[Image: source:[^\]]*\]",
            RegexOptions.Singleline | RegexOptions.Compiled);

        // Text that opens one of these is Claude Code talking, not the owner: a slash command's own lines (the same list
        // WasCutOff skips) and a background task's report in case an older version wrote it without an origin.
        static readonly IReadOnlyList<string> NotAPrompt = [.. ClaudeTranscript.LocalCommandPrefixes, "<task-notification>", "Another Claude session sent a message"];

        static string? Str(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // The line's own uuid. A line without one (a hand-made test line, an unknown version) gets a number that is
        // unique within the lane; it is only a key for the page to match one snapshot's item with the next.
        static string IdOf(JsonElement root, Lane lane) => Str(root, "uuid") ?? lane.NextId();
    }

    // One lane's items. A node is either a finished item or a run of steps still open to more.
    sealed class Lane(int maxItems)
    {
        readonly List<Node> nodes = [];
        readonly Dictionary<string, StepState> steps = new(StringComparer.Ordinal);
        readonly HashSet<string> ids = new(StringComparer.Ordinal);
        readonly int max = Math.Max(1, maxItems);
        int counter;

        public int Count => nodes.Count;
        public string NextId() => "n" + ++counter;

        public void AddItem(ChatItem item)
        {
            if (Seen(item.Id)) return;
            Append(new Node { Item = item });
        }

        // A LINE WRITTEN AGAIN. Some transcripts append an assistant line a second time, same uuid, far later in the file
        // (measured 2026-11-28: 336 text lines and 108 narrations on this machine). It is the same message, not a new one,
        // so an item whose id is already kept is not added again; without this the bubble showed twice and the panel got
        // two slots for one key. Only kept items are remembered, so the set stays as small as the lane.
        bool Seen(string id) => ids.Contains(id);

        public void AddUserText(string id, string text, int images, Maybe<DateTimeOffset> at)
        {
            if (Seen(id)) return;
            // The same prompt can be written twice, as a queued_command and then as the user line it became; the
            // second copy is not a second message.
            if (nodes.Count > 0 && nodes[^1].Item is ChatMessage { Role: ChatRole.User } last && last.Text == Cut(text) && last.Images == images) return;
            Append(new Node { Item = new ChatMessage(id, ChatRole.User, Cut(text), images, false, at) });
        }

        // Another session's message. Like a prompt, the same message written twice in a row is shown once (the two
        // shapes were never seen together, but nothing in Claude Code promises that).
        public void AddPeerText(string id, string from, string text, Maybe<DateTimeOffset> at)
        {
            if (Seen(id)) return;
            if (nodes.Count > 0 && nodes[^1].Item is ChatMessage { Role: ChatRole.Peer } last && last.From == from && last.Text == Cut(text)) return;
            Append(new Node { Item = new ChatMessage(id, ChatRole.Peer, Cut(text), 0, false, at) { From = from } });
        }

        // A KEEP-WARM ROUND UNDER WAY (task 86b48f4a): set by AddRound, cleared by the next prompt that is not the round's.
        // While it is set, Claude's text is its "OK" and is not drawn; an API error still is, since it says why a session
        // stopped, and so is any step (a round uses no tools, so a step would be real work worth seeing).
        bool inRound;

        // The ids of the replies a round swallowed, so the same line written again later (see Seen) is not drawn then.
        // One or two per round, and a round comes at most hourly, so the set stays tiny.
        readonly HashSet<string> swallowed = new(StringComparer.Ordinal);

        /// <summary>A keep-warm round's prompt: one KeptWarm marker, and the replies until the next prompt are swallowed.
        /// A copy of a line already kept marks nothing again and starts no round.</summary>
        public void AddRound(string id, Maybe<DateTimeOffset> at)
        {
            if (Seen(id)) return;
            Append(new Node { Item = new ChatMarker(id, ChatMarkerKind.KeptWarm, at) });
            inRound = true;
        }

        public void EndRound() => inRound = false;

        public void AddClaudeText(string id, string? messageId, string? text, bool isError, Maybe<DateTimeOffset> at)
        {
            if (string.IsNullOrWhiteSpace(text) || Seen(id) || swallowed.Contains(id)) return;
            if (inRound && !isError)
            {
                swallowed.Add(id);
                return;
            }
            // Two adjacent text lines of one API message are one message (Claude's text in two blocks); text before and
            // after a tool use are two, because a run of steps sits between them.
            if (messageId is not null && nodes.Count > 0 && nodes[^1] is { MessageId: { } previous, Item: ChatMessage { Role: ChatRole.Claude } message } node && previous == messageId)
            {
                node.Item = message with { Text = Cut(message.Text + "\n\n" + text.Trim()) };
                return;
            }
            Append(new Node { MessageId = messageId, Item = new ChatMessage(id, ChatRole.Claude, Cut(text.Trim()), 0, isError, at) });
        }

        /// <summary>Adds a step; false for a step already kept (a line written again), which changes nothing.</summary>
        public bool AddStep(string id, StepKind kind, string label, Maybe<DateTimeOffset> at, bool housekeeping, string tool = "", string detail = "")
        {
            if (steps.ContainsKey(id)) return false;
            if (nodes.Count == 0 || nodes[^1].Run is null) Append(new Node { Run = [], Id = id, At = at });
            var run = nodes[^1];
            var step = new StepState(id, kind, label, at) { Housekeeping = housekeeping, Tool = tool, Detail = detail };
            run.Run!.Add(step);
            steps[id] = step;
            if (!housekeeping) stepCount++;
            return true;
        }

        // Every step the lane has seen, housekeeping left out, trimmed ones included: a subagent's "23 steps" (task de58043b).
        int stepCount;

        /// <summary>The tool a kept step called, so its result can be read by that tool's shape; null for a step not kept.</summary>
        public string? ToolOf(string toolUseId) => steps.TryGetValue(toolUseId, out var step) ? step.Tool : null;

        // A result for a step that is not kept (trimmed, or from the other lane) changes nothing.
        public void Finish(string toolUseId, bool failed, ChatStepResults.Outcome? outcome = null)
        {
            if (!steps.TryGetValue(toolUseId, out var step)) return;
            step.Done = true;
            step.Failed = failed;
            if (outcome is null) return;
            step.Result = outcome.Result;
            step.Output = outcome.Output;
            step.More = outcome.More;
        }

        // ---- the turn (task e89c5fa8) ----------------------------------------------------------------------------------
        //
        // A TURN is Claude's work between a prompt and the line that ends it (ClaudeChat.ChatBuilder: a prompt, a queued
        // prompt, another session's message, a background report, a Stop hook's nudge or a tool's result starts or
        // continues one; "end_turn", an API error or an Esc ends it). The page draws "Working · 1 m 12 s" from it, and
        // opens the turn's steps while it lasts. What the transcript cannot say is whether the PROCESS still runs: a
        // session killed mid-turn has no end line. The page therefore shows a turn only for a live session.
        bool working;
        Maybe<DateTimeOffset> since;

        // How many lines have asked for a turn to start, one already under way included (ChatBuilder.Add reads it to see a
        // line start a turn, task 1d876eae: a stopped turn still reads as under way, so `since` does not move for the next).
        public int TurnStarts { get; private set; }
        // Output tokens per API message of the turn. One reply is several lines (one per block) carrying the same message's
        // usage, so a message is counted once, at the last value written for it.
        readonly Dictionary<string, long> spent = new(StringComparer.Ordinal);
        long spentUnnamed;

        public void StartTurn(Maybe<DateTimeOffset> at)
        {
            TurnStarts++;
            // A turn held by the usage limit was never sent (see "held by the usage limit"), so a prompt during the hold
            // (Deskbar's wake, the owner's words) starts the turn afresh at its own time; otherwise the clock would count
            // the whole hold once the first reply lifts it.
            if (working && !held) return;
            working = true;
            since = at;
            spent.Clear();
            spentUnnamed = 0;
            // A list Claude finished in an earlier turn is not this turn's plan: the terminal stops drawing a list once
            // every item is done, so the page drops it here rather than showing "4 of 4 done" through every later turn.
            if (plan.Count > 0 && plan.All(p => p.State == PlanState.Done))
            {
                plan.Clear();
                planCreating.Clear();
            }
        }

        // An end line written BEFORE the turn began is a copy of an old one (Claude Code re-appends earlier lines, see the
        // file's comment on lines written twice): it ends the turn it came from, which is long over, not this one.
        public void EndTurn(Maybe<DateTimeOffset> at)
        {
            if (at.HasValue && since.HasValue && at.Value < since.Value) return;
            working = false;
        }

        // ---- held by the usage limit (task c068d020) ------------------------------------------------------------------
        //
        // "working, or limited?" (Petre, 2026-12-08, a screenshot): a task's page said "Working · thinking · turn 8 m 47 s"
        // right under Claude Code's "You've hit your 5-hour limit · resets 5:30pm". Measured in that session's transcript:
        // the limit's error ended the turn at 12:56:37.765, and 59 ms later Claude Code wrote a finished subagent's report
        // as a user line. A report starts a turn (AddUser), but Claude Code sent nothing: no request, no reply and no second
        // error followed until Deskbar woke the session 39 minutes later, and only then did the report go out with the wake.
        // A prompt typed after a limit stop is different (measured over this machine's transcripts the same day): Claude
        // Code sends it, and the refusal comes back in under a second.
        // So a turn started after a limit stop is not shown as work until the API has answered again: the first reply, or
        // an error that is not the limit's, ends the hold, and another limit error keeps it. While held, Progress says the
        // session is not working, which hides the page's working line and plan (ChatProgressPanel) and keeps a finished
        // task's page from reading as Claude working (InboxTabs.WithTurnUnderWay). The cost is a few seconds after a
        // resume, between Deskbar's prompt and the first reply line, when the page shows no working line yet.
        // Claude Code re-appends earlier lines (the file's comment on lines written twice), so a copy is placed by its time:
        // a limit error older than the last answer, or an answer older than the last limit error, changes nothing.
        bool held;
        Maybe<DateTimeOffset> heldAt;
        Maybe<DateTimeOffset> answeredAt;

        public void LimitStopped(Maybe<DateTimeOffset> at)
        {
            if (at.HasValue && answeredAt.HasValue && at.Value < answeredAt.Value) return;
            held = true;
            heldAt = Latest(heldAt, at);
        }

        public void Answered(Maybe<DateTimeOffset> at)
        {
            if (at.HasValue && heldAt.HasValue && at.Value < heldAt.Value) return;
            held = false;
            answeredAt = Latest(answeredAt, at);
        }

        // Each moment only moves forward: a line with no time, or an older one, keeps the one already known.
        static Maybe<DateTimeOffset> Latest(Maybe<DateTimeOffset> known, Maybe<DateTimeOffset> at) =>
            !at.HasValue ? known : !known.HasValue || at.Value > known.Value ? at : known;

        public void Spent(string? messageId, long tokens)
        {
            if (!working || tokens < 0) return;
            if (messageId is null) spentUnnamed += tokens;
            else spent[messageId] = tokens;
        }

        // ---- the to-do list (task e89c5fa8) ----------------------------------------------------------------------------
        //
        // What the terminal draws under "Update Todos" and beside the spinner. Claude Code has had two tools for it, and
        // both are read (measured 2026-11-30 on this machine's transcripts):
        //   * TodoWrite {todos:[{content, status, activeForm}]}: each call is the WHOLE list, so it replaces what was kept;
        //   * TaskCreate {subject, description, activeForm}, whose result names the new item ({task:{id, subject}}), then
        //     TaskUpdate {taskId, status, subject?}: one item at a time, by that id. Status "deleted" takes it off.
        // Status is "pending", "in_progress" or "completed". At most MaxPlan items are kept (a list longer than that is not
        // a plan anyone reads on a page).
        const int MaxPlan = 50;
        readonly List<PlanEntry> plan = [];
        readonly Dictionary<string, PlanEntry> planCreating = new(StringComparer.Ordinal);

        public void PlanStep(string tool, string toolUseId, JsonElement input)
        {
            string? Str(JsonElement e, string name) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            switch (tool)
            {
                case "TodoWrite" when input.ValueKind == JsonValueKind.Object && input.TryGetProperty("todos", out var todos) && todos.ValueKind == JsonValueKind.Array:
                    plan.Clear();
                    planCreating.Clear();
                    plan.AddRange(todos.EnumerateArray()
                        .Where(t => Str(t, "content") is { Length: > 0 })
                        .Take(MaxPlan)
                        .Select(t => new PlanEntry(null, Str(t, "content")!, StateOf(Str(t, "status")))));
                    break;
                // A full list makes room by dropping what is done, so a long session's items keep following Claude's
                // list instead of stopping at MaxPlan for good.
                case "TaskCreate" when Str(input, "subject") is { Length: > 0 } subject
                                       && (plan.Count < MaxPlan || plan.RemoveAll(p => p.State == PlanState.Done) > 0):
                    var entry = new PlanEntry(null, subject, PlanState.Pending);
                    plan.Add(entry);
                    planCreating[toolUseId] = entry;
                    break;
                case "TaskUpdate" when Str(input, "taskId") is { } taskId && plan.FirstOrDefault(p => p.TaskId == taskId) is { } item:
                    if (Str(input, "status") == "deleted") plan.Remove(item);
                    else
                    {
                        if (Str(input, "status") is { } status) item.State = StateOf(status);
                        if (Str(input, "subject") is { Length: > 0 } renamed) item.Text = renamed;
                    }
                    break;
            }
        }

        // A TaskCreate's result gives the item the id its later TaskUpdates name.
        public void PlanCreated(string toolUseId, string? taskId)
        {
            if (taskId is null || !planCreating.Remove(toolUseId, out var entry)) return;
            entry.TaskId = taskId;
        }

        static PlanState StateOf(string? status) => status switch
        {
            "completed" => PlanState.Done,
            "in_progress" => PlanState.Active,
            _ => PlanState.Pending,
        };

        // ---- what runs in the background (task de58043b) ------------------------------------------------------------------
        //
        // "when task has subagents running, i want to see it in the progress as well". Claude can start work that goes on
        // after its own step, and even its turn, has ended: a subagent (Agent with run_in_background, or any Agent in a
        // session that runs them in the background), a command (Bash or PowerShell with run_in_background) or a Monitor.
        // Measured 2026-12-01 over this machine's transcripts:
        //   * THE LAUNCH is the step's result, at once. Its toolUseResult says which job it started: a subagent's carries
        //     status "async_launched", agentId, description and resolvedModel; a command's carries backgroundTaskId; a
        //     Monitor's carries taskId, timeoutMs and persistent.
        //   * THE END is Claude Code's report, a <task-notification> naming the job's <task-id> and its <status>
        //     (completed, failed, killed, stopped). It is written when it arrives, as a queue-operation "enqueue" line, and
        //     again as a prompt (a user line or a queued_command) when Claude takes it, so a job ends at the first copy.
        //     A subagent reports each time it stops, so one that a SendMessage started again reports again.
        //   * THE CHECKS. A turn's turn_duration line carries pendingBackgroundAgentCount, written only when it is above
        //     0: Claude Code's own count of subagents still out. Counting launches, restarts and reports this way agreed
        //     with it at 3,984 of 4,048 turn ends; the rest were a report written just after the turn's end or a restart
        //     that never ran, so a count of 0 ends every subagent kept as running. And a new process (Session start lines,
        //     ChatBuilder.AddSessionStart) ends every job, since the old process took them with it; after a resume Claude
        //     Code also reports each as stopped.
        // The step that launched a job says "in the background" while it runs and how it ended after.
        const int MaxBackground = 50;
        readonly Dictionary<string, Job> background = new(StringComparer.Ordinal);
        // Jobs that ended, so a late report can still say how (failed, stopped) and a message can start a subagent again.
        readonly Dictionary<string, Job> ended = new(StringComparer.Ordinal);

        public void Launched(string toolUseId, string tool, JsonElement result, Maybe<DateTimeOffset> at)
        {
            if (result.ValueKind != JsonValueKind.Object || !steps.TryGetValue(toolUseId, out var step)) return;
            var job = tool switch
            {
                "Agent" or "Task" when Text(result, "status") == "async_launched" && Text(result, "agentId") is { Length: > 0 } agent =>
                    new Job(agent, BackgroundKind.Agent, Text(result, "description") ?? step.Label, toolUseId, at) { Model = ModelName(Text(result, "resolvedModel")) },
                "Bash" or "PowerShell" when Text(result, "backgroundTaskId") is { Length: > 0 } command =>
                    new Job(command, BackgroundKind.Command, step.Label, toolUseId, at),
                "Monitor" when Text(result, "taskId") is { Length: > 0 } monitor =>
                    new Job(monitor, BackgroundKind.Monitor, step.Label, toolUseId, at)
                    {
                        // A Monitor that is not persistent stops at its timeout; past it, it is not shown even if no report came.
                        // A value that is not a number (null, a string) is no timeout; TryGetInt64 would throw on it.
                        Until = !IsTrue(result, "persistent") && at.HasValue && result.TryGetProperty("timeoutMs", out var t)
                                && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms)
                            ? at.Value.AddMilliseconds(ms) : Maybe<DateTimeOffset>.None,
                    },
                // A SUBAGENT STARTED AGAIN WHOSE FIRST LAUNCH THE READER NEVER SAW (Deskbar task a4094a85). Messaged restarts
                // a subagent it knows ended; a reader that began on the file's tail after the launch knows none, so the
                // SendMessage's own result, which names the subagent it resumed (resumedAgentId, measured 2026-12-12 on a
                // plan-then-build run), starts it here. Only one the reader does not know: a known one is Messaged's.
                "SendMessage" when Text(result, "resumedAgentId") is { Length: > 0 } resumed
                                   && !background.ContainsKey(resumed) && !ended.ContainsKey(resumed) =>
                    new Job(resumed, BackgroundKind.Agent, step.Label, toolUseId, at),
                _ => null,
            };
            if (job is null) return;
            // A COPY OF THE LAUNCH (Claude Code re-appends old lines, see Seen). The ids never repeat for a new launch (a
            // subagent's restart is a SendMessage, Messaged), so a launch already ended is that job's old line: it brings
            // nothing back, and the step keeps saying how the job ended (Finish has just put the launch's own result there).
            if (ended.TryGetValue(job.Id, out var gone))
            {
                Say(gone, gone.Outcome, gone.Failed);
                return;
            }
            // A copy while the job still runs keeps the first launch's clock.
            if (!background.ContainsKey(job.Id)) background[job.Id] = job;
            if (background.Count > MaxBackground)
                Retire(background.Values.OrderBy(j => j.Since.GetValueOrDefault()).First(), Assumed, "", failed: false, at);
            Say(job, "in the background", failed: false);
        }

        // How a job ended: by its own report (Claude Code's status), by Claude Code's count at a turn's end saying none is
        // pending (Assumed, which a later report may still put in words), or with the process (Session).
        const string Assumed = "assumed";
        const string Session = "session";

        /// <summary>A report of Claude Code's: every <c>&lt;task-notification&gt;</c> in the text with a task id and a status ends that job.</summary>
        public void Notified(string? text, Maybe<DateTimeOffset> at)
        {
            if (text is null || !text.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal)) return;
            foreach (Match report in Report.Matches(text))
            {
                // ONE REPORT, ONE END. Each report is written up to twice (queue, then prompt), and the later copy can come
                // after a SendMessage restarted the subagent: it is still the earlier run's report and must not end the new
                // run. A report is known by its own block's text (a restarted run's report says other things), so a copy
                // already handled is skipped. The set is cut back when it grows, oldest first.
                var block = BlockOf(text, report.Index);
                if (!handled.Add(block)) continue;
                handledOrder.Enqueue(block);
                if (handledOrder.Count > MaxHandled) handled.Remove(handledOrder.Dequeue());
                End(report.Groups["id"].Value.Trim(), report.Groups["status"].Value.Trim(), at);
            }
        }

        const int MaxHandled = 200;
        readonly HashSet<string> handled = new(StringComparer.Ordinal);
        readonly Queue<string> handledOrder = new();

        // The report's whole <task-notification> block from where it starts, to its closing tag or the text's end.
        static string BlockOf(string text, int start)
        {
            var close = text.IndexOf("</task-notification>", start, StringComparison.Ordinal);
            return close < 0 ? text[start..] : text[start..close];
        }

        /// <summary>Claude stopped a job itself (TaskStop): no report follows, so it ends here.</summary>
        public void Stopped(string id, Maybe<DateTimeOffset> at) => End(id, "stopped", at);

        // A report. Every report comes twice (the queue's copy, then the prompt's), and an old line can be written again, so:
        //   * for a running job, a report older than its clock is an earlier run's (a subagent a SendMessage restarted) and
        //     ends nothing;
        //   * for an ended job, only a job whose end was Assumed takes the report's words; a second copy of the report that
        //     ended it changes nothing (it would stretch "finished after" to the later copy's time), and a job that ended
        //     with the session keeps saying so (after a resume Claude Code reports each one as stopped).
        void End(string id, string status, Maybe<DateTimeOffset> at)
        {
            if (status is "running" or "pending" or "") return;
            var job = background.TryGetValue(id, out var running) ? running
                : ended.TryGetValue(id, out var gone) && gone.EndedAs == Assumed ? gone
                : null;
            if (job is null || (at.HasValue && job.Since.HasValue && at.Value < job.Since.Value)) return;
            Retire(job, status, status switch
            {
                "completed" => "finished" + (at.HasValue && job.Since.HasValue ? " after " + ChatStepResults.Duration(at.Value - job.Since.Value) : ""),
                "failed" => "failed",
                "killed" or "stopped" => "stopped",
                _ => status,
            }, failed: status == "failed", at);
        }

        /// <summary>Claude Code says how many subagents it still waits on at a turn's end; none means none runs.</summary>
        public void TurnEnded(int pending, Maybe<DateTimeOffset> at)
        {
            if (pending > 0) return;
            // A copy of an old turn's end (see Seen) is older than a subagent launched since, which it does not end.
            foreach (var job in background.Values.Where(j => j.Kind == BackgroundKind.Agent && !(at.HasValue && j.Since.HasValue && at.Value < j.Since.Value)).ToList())
                Retire(job, Assumed, "finished", failed: false, at);
        }

        /// <summary>A new process on the transcript: what the old one ran in the background is gone.</summary>
        public void ProcessStarted(Maybe<DateTimeOffset> at)
        {
            foreach (var job in background.Values.Where(j => !(at.HasValue && j.Since.HasValue && at.Value < j.Since.Value)).ToList())
                Retire(job, Session, "ended with the session", failed: false, at);
        }

        /// <summary>SendMessage to a subagent that has finished starts it again (measured: it then reports once more). The caller
        /// passes only a SendMessage step seen for the first time, so a copy of an old one restarts nothing; and a message older
        /// than the job's end is from before it ended.</summary>
        public void Messaged(string to, Maybe<DateTimeOffset> at)
        {
            if (!ended.TryGetValue(to, out var job) || job.Kind != BackgroundKind.Agent) return;
            if (at.HasValue && job.EndedAt.HasValue && at.Value < job.EndedAt.Value) return;
            ended.Remove(to);
            background[to] = job with { Since = at, EndedAs = "", Outcome = "", Failed = false, EndedAt = Maybe<DateTimeOffset>.None };
            Say(job, "in the background", failed: false);
        }

        // A job stops running: kept in `ended` with how it ended, and its step says so.
        void Retire(Job job, string endedAs, string outcome, bool failed, Maybe<DateTimeOffset> at)
        {
            background.Remove(job.Id);
            var gone = job with { EndedAs = endedAs, Outcome = outcome, Failed = failed, EndedAt = at };
            ended[job.Id] = gone;
            if (ended.Count > MaxBackground * 2) ended.Remove(ended.Values.OrderBy(j => j.Since.GetValueOrDefault()).First().Id);
            Say(gone, outcome, failed);
        }

        // The launching step's result line; a step trimmed from the lane is simply not there to change.
        void Say(Job job, string result, bool failed)
        {
            if (!steps.TryGetValue(job.StepId, out var step)) return;
            step.Result = result;
            step.Output = "";
            step.More = 0;
            step.Failed = failed;
        }

        // "claude-sonnet-5-5" is "Sonnet", as the terminal names a subagent's model; anything else stays as written.
        static string ModelName(string? model) =>
            model is null ? "" : ModelFamily.Match(model) is { Success: true } m ? char.ToUpperInvariant(m.Groups[1].Value[0]) + m.Groups[1].Value[1..] : model;

        static readonly Regex ModelFamily = new(@"^claude-([a-z]+)", RegexOptions.Compiled);

        // One report: its task id and its status, both inside the same <task-notification> block.
        static readonly Regex Report = new(
            @"<task-notification>(?:(?!</task-notification>).)*?<task-id>(?<id>[^<]+)</task-id>(?:(?!</task-notification>).)*?<status>(?<status>[^<]+)</status>",
            RegexOptions.Singleline | RegexOptions.Compiled);

        static string? Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static bool IsTrue(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        sealed record Job(string Id, BackgroundKind Kind, string Label, string StepId, Maybe<DateTimeOffset> Since)
        {
            public string Model { get; init; } = "";
            public Maybe<DateTimeOffset> Until { get; init; }
            // Set once it has ended (Retire): how, the step's words for it, whether it failed, and when.
            public string EndedAs { get; init; } = "";
            public string Outcome { get; init; } = "";
            public bool Failed { get; init; }
            public Maybe<DateTimeOffset> EndedAt { get; init; }
        }

        // A turn held by the usage limit is not work (see "held by the usage limit").
        public ChatProgress Progress() => new(working && !held, since, spent.Values.Sum() + spentUnnamed,
            plan.Select(p => new PlanItem(p.Text, p.State)).ToList())
        {
            StepCount = stepCount,
            Background = background.Values.OrderBy(j => j.Since.GetValueOrDefault())
                .Select(j => new BackgroundJob(j.Id, j.Kind, j.Label, j.Since) { Model = j.Model, Until = j.Until })
                .ToList(),
        };

        sealed class PlanEntry(string? taskId, string text, PlanState state)
        {
            public string? TaskId { get; set; } = taskId;
            public string Text { get; set; } = text;
            public PlanState State { get; set; } = state;
        }

        void Append(Node node)
        {
            nodes.Add(node);
            if (node.Item is { } added) ids.Add(added.Id);
            // Trim in batches (when twice the cap is held) so the list is not shifted on every line; Snapshot returns
            // only the last `max` either way. The tool ids of a trimmed run, and a trimmed item's id, go with it.
            if (nodes.Count <= max * 2) return;
            var drop = nodes.Count - max;
            foreach (var gone in nodes.Take(drop))
            {
                if (gone.Item is { } item) ids.Remove(item.Id);
                if (gone.Run is not null)
                    foreach (var step in gone.Run) steps.Remove(step.Id);
            }
            nodes.RemoveRange(0, drop);
        }

        public IReadOnlyList<ChatItem> Snapshot() =>
            nodes.Skip(Math.Max(0, nodes.Count - max))
                .Select(n => n.Item ?? new ChatSteps(n.Id!, n.Run!.Select(s => new ChatStep(s.Id, s.Kind, s.Label, s.Failed, s.Done, s.At)
                {
                    Housekeeping = s.Housekeeping, Tool = s.Tool, Detail = s.Detail, Result = s.Result, Output = s.Output, More = s.More,
                }).ToList(), n.At))
                .ToList();

        static string Cut(string text) => text.Length <= MaxTextLength ? text : text[..(MaxTextLength - 1)] + "…";

        sealed class Node
        {
            public ChatItem? Item;
            public string? MessageId;
            public List<StepState>? Run;
            public string? Id;
            public Maybe<DateTimeOffset> At = Maybe<DateTimeOffset>.None;
        }

        sealed class StepState(string id, StepKind kind, string label, Maybe<DateTimeOffset> at)
        {
            public string Id { get; } = id;
            public StepKind Kind { get; } = kind;
            public string Label { get; } = label;
            public Maybe<DateTimeOffset> At { get; } = at;
            public bool Done;
            public bool Failed;
            public bool Housekeeping;
            public string Tool = "";
            public string Detail = "";
            public string Result = "";
            public string Output = "";
            public int More;
        }
    }
}

/// <summary>One thing in the chat. <see cref="Id"/> is stable for as long as the item exists, so a page can match an
/// item of one snapshot with the next and redraw only what changed: a run of steps keeps its Id while it grows.</summary>
public abstract record ChatItem(string Id, Maybe<DateTimeOffset> At);

/// <summary>Who wrote a message: the owner, this session's Claude, or another Claude session (SendMessage across sessions).</summary>
public enum ChatRole { User, Claude, Peer }

/// <summary>A message. <see cref="Images"/> is how many pictures the owner attached (their bytes are not in the chat).
/// <see cref="IsError"/> is Claude Code's own report of an API error (a usage limit, an overloaded server) written in
/// Claude's place.</summary>
public sealed record ChatMessage(string Id, ChatRole Role, string Text, int Images, bool IsError, Maybe<DateTimeOffset> At) : ChatItem(Id, At)
{
    /// <summary>For a <see cref="ChatRole.Peer"/> message, the sending session's name as Claude Code gave it (its title,
    /// often cut with "…"), or empty when it gave none. Empty for the other roles.</summary>
    public string From { get; init; } = "";
}

/// <summary>The steps Claude took between two messages, oldest first. The item's At is its first step's.</summary>
public sealed record ChatSteps(string Id, IReadOnlyList<ChatStep> Steps, Maybe<DateTimeOffset> At) : ChatItem(Id, At);

public enum ChatMarkerKind { Compacted, Interrupted, KeptWarm }

/// <summary>A break in the chat: Claude Code compacted the conversation here, the owner pressed Esc, or Deskbar kept the
/// session's prompt cache warm (a keep-warm round, task 86b48f4a, whose prompt and "OK" are not drawn).</summary>
public sealed record ChatMarker(string Id, ChatMarkerKind Kind, Maybe<DateTimeOffset> At) : ChatItem(Id, At)
{
    /// <summary>For KeptWarm: how many rounds in a row this one line stands for (ClaudeChatStream.Build folds a run of
    /// them into its last). 1 for a single round and for every other kind.</summary>
    public int Rounds { get; init; } = 1;

    /// <summary>For KeptWarm folded from several rounds: when the first of them came. None for a single round.</summary>
    public Maybe<DateTimeOffset> Since { get; init; }
}

public enum StepKind { Read, Edit, Write, Run, Search, Web, Subagent, Plan, Other }

/// <summary>
/// One tool use. <see cref="Label"/> is the target without a verb ("Dock.cs", "dotnet test"), at most 60 characters.
/// <see cref="Done"/> is false while no result has been seen (still running, or the session was cut off) and
/// <see cref="Failed"/> is true when the result said it failed; a step with no result is never Failed.
/// </summary>
public sealed record ChatStep(string Id, StepKind Kind, string Label, bool Failed, bool Done, Maybe<DateTimeOffset> At)
{
    /// <summary>A call of Deskbar's own shim (`deskbar.cmd task ...`), which the page leaves out (ClaudeChatStream, ClaudeChat.IsHousekeeping).</summary>
    public bool Housekeeping { get; init; }

    /// <summary>The tool's own name as the transcript has it ("Bash", "Edit", "mcp__x__y"); empty for a hand-made step.</summary>
    public string Tool { get; init; } = "";

    /// <summary>The call as the terminal writes it inside Tool(...): a command's first line, a path, a pattern (ChatStepResults).</summary>
    public string Detail { get; init; } = "";

    /// <summary>What the step showed, in one short line ("260 lines", "+14 −3", an error); empty until it ends or when it said nothing.</summary>
    public string Result { get; init; } = "";

    /// <summary>The first lines it showed, joined by "\n" (a string, so two snapshots of one step compare equal by value).</summary>
    public string Output { get; init; } = "";

    /// <summary>How many lines it showed beyond <see cref="Output"/>.</summary>
    public int More { get; init; }

    /// <summary>
    /// The Stop button ended the turn while this step ran (task 1d876eae, ClaudeChatSource.Stopped): `claude stop` kills the
    /// process, so no result is ever written for it. Not running, not failed; the page says "stopped". Done stays false.
    /// </summary>
    public bool Stopped { get; init; }
}

/// <summary>Where an item of Claude's to-do list stands.</summary>
public enum PlanState { Pending, Active, Done }

/// <summary>One item of Claude's to-do list (TodoWrite, or TaskCreate and TaskUpdate).</summary>
public sealed record PlanItem(string Text, PlanState State);

/// <summary>
/// Claude's progress as the transcript tells it (task e89c5fa8): whether a turn is under way and since when, the output
/// tokens it has spent, and its to-do list. <see cref="Working"/> says nothing about the process: a session killed mid-turn
/// still reads as working, so a page shows it only for a live session.
/// </summary>
public sealed record ChatProgress(bool Working, Maybe<DateTimeOffset> Since, long OutputTokens, IReadOnlyList<PlanItem> Plan)
{
    public static readonly ChatProgress None = new(false, Maybe<DateTimeOffset>.None, 0, []);

    /// <summary>What Claude started that still runs after its step ended (task de58043b), oldest first. Unlike
    /// <see cref="Working"/> it outlives the turn: a subagent goes on after Claude has said "I'll wait for the tests".</summary>
    public IReadOnlyList<BackgroundJob> Background { get; init; } = [];

    /// <summary>How many steps the transcript has shown in all, Deskbar's housekeeping left out (a subagent's "23 steps").</summary>
    public int StepCount { get; init; }

    /// <summary>
    /// The session's permission mode as its transcript last named it (task 423db406), none when it named none. Written only
    /// at turn boundaries, so the task's page prefers the hooks' word (TaskService.ModeOf) and uses this after a restart.
    /// </summary>
    public Maybe<SessionMode> Mode { get; init; }

    /// <summary>
    /// The id ("uuid") of the main conversation's last user or assistant entry, the one ClaudeTranscript.LastTurnId names
    /// and TaskSession.StoppedTurn keeps for a turn the Stop button ended (task 1d876eae). The page compares the two to end
    /// a stopped turn the transcript leaves open (ClaudeChatSource.Stopped). None before such an entry.
    /// </summary>
    public Maybe<string> LastTurn { get; init; }

    /// <summary>
    /// When the main conversation was handed a task comment, and with what words, oldest first: the transcript's own time
    /// for each delivery line (ChatBuilder.DeliveredComment, Deskbar task 9c1884f5). The task's chat places a comment read
    /// later than it was posted at the delivery that holds its words (CommentTake.TakenAt, TasksWindow.StreamAt). Empty
    /// when none was read.
    /// </summary>
    public IReadOnlyList<CommentTake> CommentsTaken { get; init; } = [];

    // By value, the plan and the background included: the page compares two polls' progress to know whether to draw again.
    public bool Equals(ChatProgress? other) =>
        other is not null && Working == other.Working && Since == other.Since && OutputTokens == other.OutputTokens && Plan.SequenceEqual(other.Plan)
        && StepCount == other.StepCount && Background.SequenceEqual(other.Background) && Mode == other.Mode && LastTurn == other.LastTurn
        && CommentsTaken.SequenceEqual(other.CommentsTaken);

    public override int GetHashCode() => HashCode.Combine(Working, Since, OutputTokens, Plan.Count, Background.Count);
}

/// <summary>
/// One delivery of a task comment to a session (ChatProgress.CommentsTaken): when the transcript says it reached the
/// session, and the delivered text with its whitespace folded (<see cref="Normalized"/>), cut to <see cref="MaxText"/>.
/// </summary>
public sealed record CommentTake(DateTimeOffset At, string Text)
{
    /// <summary>How much of a delivery's text is kept: enough for several comments delivered together.</summary>
    public const int MaxText = 8000;

    // How many of a comment's first characters must be found in a delivery for it to be the comment's.
    const int Probe = 60;

    // How far a delivery may be stamped BEFORE the comment was posted (review finding 4): the delivery's time is the
    // session's PC's clock and the comment's is this PC's, and a server a few seconds behind would otherwise put a fast
    // wake before the comment and lose it. The words decide which delivery it is, so the window can be generous.
    static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(2);

    /// <summary>Text with every run of whitespace one space, trimmed and cut to <see cref="MaxText"/>.</summary>
    public static string Normalized(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim() is var folded && folded.Length > MaxText ? folded[..MaxText] : folded;

    /// <summary>
    /// When the comment with <paramref name="words"/>, posted at <paramref name="posted"/> and marked read on this PC at
    /// <paramref name="marked"/>, reached the session: the earliest delivery between the two (with the clock slack) whose
    /// text holds the comment's first words. None when no delivery does: a comment that opens with an image, whose
    /// delivered form is the expanded path, or one older than the deliveries kept, stays at its mark.
    /// </summary>
    public static Maybe<DateTimeOffset> TakenAt(IReadOnlyList<CommentTake> takes, string words, DateTimeOffset posted, DateTimeOffset marked) =>
        Normalized(words) is { Length: > 0 } folded && folded[..Math.Min(Probe, folded.Length)] is var probe
            ? takes.Where(take => take.At >= posted - ClockSlack && take.At < marked && take.Text.Contains(probe, StringComparison.Ordinal))
                .Select(take => take.At).DefaultIfEmpty().Min() is var first && first != default ? first : Maybe<DateTimeOffset>.None
            : Maybe<DateTimeOffset>.None;
}

/// <summary>What kind of work runs in the background: a subagent, a shell command, or a Monitor.</summary>
public enum BackgroundKind { Agent, Command, Monitor }

/// <summary>
/// One piece of work Claude started in the background and that has not reported back (task de58043b). <see cref="Id"/> is
/// Claude Code's own (a subagent's agentId, a command's or Monitor's task id). <see cref="Label"/> is the subagent's
/// description or the command's first words. For a subagent, <see cref="Model"/> is its model's family ("Sonnet"), and
/// <see cref="Steps"/> and <see cref="Doing"/> come from its own transcript (ClaudeChatReader): how many steps it has taken
/// and the one under way, null between steps. <see cref="Until"/> is when a Monitor times out, if it does.
/// </summary>
public sealed record BackgroundJob(string Id, BackgroundKind Kind, string Label, Maybe<DateTimeOffset> Since)
{
    public string Model { get; init; } = "";
    public Maybe<DateTimeOffset> Until { get; init; }
    public int Steps { get; init; }
    public ChatStep? Doing { get; init; }
}

/// <summary>What one <see cref="ClaudeChatReader.Read"/> found. <see cref="Items"/> is the chat as it is now (the last
/// maxItems), <see cref="Changed"/> is false when the file held nothing new and the items are the ones last returned.</summary>
public sealed record ChatUpdate(IReadOnlyList<ChatItem> Items, bool Changed, long Position)
{
    /// <summary>The turn and the to-do list as the last line read left them.</summary>
    public ChatProgress Progress { get; init; } = ChatProgress.None;
}

/// <summary>
/// Reads a transcript that is still being written, a few lines per poll. A caller keeps one reader per task and calls
/// <see cref="Read"/> on a timer; it costs a file-length check when nothing was added.
///
/// Why a reader with state, and not a function from (file, position) to (new items, position): what a line means can
/// depend on lines before it. A tool's result (marking its step failed) arrives in a later chunk than the tool use, and
/// a run of steps goes on across chunks, so the new lines alone would yield a failure with no step and a second run
/// where one belongs. The reader keeps the builder's state between calls and returns the whole current chat, whose
/// items keep their Ids, so the page redraws only what differs.
///
/// A LINE IS CONSUMED ONLY WITH ITS NEWLINE. The position never moves past a half-written last line; the next call
/// reads it again whole. The file is opened with sharing for read and write, because Claude Code has it open. A file
/// that is missing, locked or shorter than the position (replaced, truncated) is not an error: missing or locked
/// means "no change", shorter means start over.
/// </summary>
public sealed class ClaudeChatReader
{
    /// <summary>How much of a file's end the first read looks at (see the cost note on <see cref="ClaudeChat"/>).</summary>
    public const long DefaultInitialTailBytes = 8L * 1024 * 1024;

    readonly int maxItems;
    readonly long initialTailBytes;
    readonly bool followSubagents;
    ClaudeChat.ChatBuilder builder;
    IReadOnlyList<ChatItem> items = [];
    ChatProgress progress = ChatProgress.None;

    /// <param name="followSubagents">Whether each running subagent's own file is read too, for its steps (the page's card).
    /// Off for the session poll's reader (Deskbar task a4094a85, ClaudeSessions.Background.cs), which needs only which jobs
    /// run and would otherwise parse every subagent's writes every poll.</param>
    public ClaudeChatReader(int maxItems = ClaudeChat.DefaultMaxItems, long initialTailBytes = DefaultInitialTailBytes, bool followSubagents = true)
    {
        this.maxItems = maxItems;
        this.initialTailBytes = Math.Max(1, initialTailBytes);
        this.followSubagents = followSubagents;
        builder = new ClaudeChat.ChatBuilder(maxItems);
    }

    /// <summary>The offset in the file just after the last line consumed.</summary>
    public long Position { get; private set; }

    /// <summary>The chat after whatever was added to <paramref name="path"/>, with each running subagent's own progress
    /// (unless the reader was made not to follow subagents).</summary>
    public ChatUpdate Read(string path) => followSubagents ? WithSubagents(path, ReadMain(path)) : ReadMain(path);

    // A RUNNING SUBAGENT'S OWN PROGRESS (task de58043b): its steps so far and the one under way. Claude Code keeps a subagent's
    // turns in its own file beside the session's, <folder>/<session>/subagents/agent-<agentId>.jsonl (measured 2026-12-01:
    // every line there is a sidechain line, which a reader of that file alone shows, see ClaudeChat's header). Each running
    // subagent gets a small reader of its own, kept while it runs and let go once it has reported, so a poll reads only
    // what each file gained, and a session with no subagent out costs nothing more. A file not written yet reads as
    // nothing (the reader's rule for a missing file). The update counts as changed when a subagent's progress changed even
    // if the session's own file did not grow: a subagent can work for minutes while its parent waits in silence. A reader
    // that starts on a subagent's file already past SubagentTailBytes counts only that tail's steps, so a page opened late on
    // a long subagent shows fewer steps than it took; accepted, as the step it is on is what the row is for.
    const int SubagentItems = 20;
    const long SubagentTailBytes = 1024 * 1024;
    readonly Dictionary<string, ClaudeChatReader> subagents = new(StringComparer.Ordinal);
    ChatProgress shown = ChatProgress.None;

    ChatUpdate WithSubagents(string path, ChatUpdate update)
    {
        var running = update.Progress.Background.Where(j => j.Kind == BackgroundKind.Agent).Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in subagents.Keys.Where(id => !running.Contains(id)).ToList()) subagents.Remove(gone);
        var progress = update.Progress;
        if (running.Count > 0)
        {
            var folder = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path), "subagents");
            progress = progress with
            {
                Background = progress.Background.Select(job =>
                {
                    if (job.Kind != BackgroundKind.Agent) return job;
                    if (!subagents.TryGetValue(job.Id, out var reader))
                        subagents[job.Id] = reader = new ClaudeChatReader(SubagentItems, SubagentTailBytes);
                    var own = reader.Read(Path.Combine(folder, "agent-" + job.Id + ".jsonl"));
                    var doing = own.Items.LastOrDefault() is ChatSteps run && run.Steps.LastOrDefault(s => !s.Housekeeping) is { Done: false } step ? step : null;
                    return job with { Steps = own.Progress.StepCount, Doing = doing };
                }).ToList(),
            };
        }
        var changed = update.Changed || !progress.Equals(shown);
        shown = progress;
        return update with { Progress = progress, Changed = changed };
    }

    ChatUpdate ReadMain(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var before = Position;
            var reset = length < Position;
            if (reset)
            {
                builder = new ClaudeChat.ChatBuilder(maxItems);
                Position = 0;
                items = [];
                progress = ChatProgress.None;
            }
            else if (length == Position) return new ChatUpdate(items, false, Position) { Progress = progress };

            var start = Position;
            var skipPartialFirstLine = start == 0 && length > initialTailBytes;
            if (skipPartialFirstLine) start = length - initialTailBytes;

            stream.Seek(start, SeekOrigin.Begin);
            var consumed = Consume(stream, length - start, skipPartialFirstLine);
            // A tail with no newline in it (one line longer than the tail) consumes nothing: stay at 0 and try again
            // whole next time rather than parking in the middle of a line.
            var position = consumed == 0 && skipPartialFirstLine ? 0 : start + consumed;
            var changed = reset || position != before;
            Position = position;
            if (changed)
            {
                items = builder.Snapshot();
                progress = builder.Progress();
            }
            return new ChatUpdate(items, changed, Position) { Progress = progress };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ChatUpdate(items, false, Position) { Progress = progress };
        }
    }

    // Reads up to `count` bytes, feeds each COMPLETE line (ended by \n) to the builder and returns how many bytes those
    // lines took, newlines included. Bytes after the last newline are left unconsumed for the next call. Lines are cut
    // on the byte 0x0A, which cannot occur inside a multi-byte UTF-8 character, so decoding a whole line is safe. With
    // `skipFirstLine` the bytes up to the first newline are counted but not parsed: they are the end of a line whose
    // start was cut off by reading only a file's tail.
    long Consume(Stream stream, long count, bool skipFirstLine)
    {
        var line = new List<byte>();
        var buffer = new byte[256 * 1024];
        long total = 0, consumed = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count - total));
            if (read == 0) break;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n') { if (!skipFirstLine) line.Add(buffer[i]); continue; }
                consumed = total + i + 1;
                if (!skipFirstLine) builder.Add(Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r'));
                skipFirstLine = false;
                line.Clear();
            }
            total += read;
        }
        return consumed;
    }
}