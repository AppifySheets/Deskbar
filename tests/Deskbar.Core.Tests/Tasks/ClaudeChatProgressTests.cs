using CSharpFunctionalExtensions;
using System.Text;
using System.Text.Json;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Task e89c5fa8: what each step showed when it ended (ChatStepResults), whether a turn is under way, and Claude's to-do list
// (ChatProgress). Every line is MADE UP in the shape measured on 2026-11-30 (ChatStepResults' header); nothing is copied
// from a real session.
public class ClaudeChatProgressTests
{
    static string J(string text) => JsonSerializer.Serialize(text);

    static string Human(string text, string at = "2026-01-02T03:04:05Z") =>
        $$$"""{"type":"user","uuid":{{{J("u-" + text)}}},"timestamp":{{{J(at)}}},"origin":{"kind":"human"},"message":{"role":"user","content":{{{J(text)}}}}}""";

    static string Said(string text, string stop, string messageId = "m1", long tokens = 10) =>
        $$$"""{"type":"assistant","uuid":{{{J("a-" + text)}}},"timestamp":"2026-01-02T03:04:06Z","message":{"id":{{{J(messageId)}}},"model":"claude-test","stop_reason":{{{J(stop)}}},"usage":{"output_tokens":{{{tokens}}}},"content":[{"type":"text","text":{{{J(text)}}}}]}}""";

    static string Tool(string id, string name, string inputJson, string cwd = @"C:\work\app", long tokens = 5, string at = "2026-01-02T03:04:07Z") =>
        $$$"""{"type":"assistant","uuid":"a-{{{id}}}","cwd":{{{J(cwd)}}},"timestamp":{{{J(at)}}},"message":{"id":"m-{{{id}}}","model":"claude-test","stop_reason":"tool_use","usage":{"output_tokens":{{{tokens}}}},"content":[{"type":"tool_use","id":{{{J(id)}}},"name":{{{J(name)}}},"input":{{{inputJson}}}}]}}""";

    static string Result(string id, string structuredJson, string content = "output", bool error = false) =>
        $$$"""{"type":"user","uuid":"r-{{{id}}}","timestamp":"2026-01-02T03:04:08Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":{{{J(id)}}},"content":{{{J(content)}}},"is_error":{{{(error ? "true" : "false")}}}}]},"toolUseResult":{{{structuredJson}}}}""";

    // ChatStepResults.MaxOutputLines: the terminal block keeps eight lines.
    const int OutputLines = 8;

    static string Input(object value) => JsonSerializer.Serialize(value);

    static ChatStep OnlyStep(IEnumerable<string> lines) =>
        Assert.Single(ClaudeChat.Parse(lines).OfType<ChatSteps>().SelectMany(r => r.Steps));

    static ChatProgress ProgressOf(params string[] lines) => ClaudeChat.ProgressOf(lines);

    // ---- what a step showed -------------------------------------------------------------------------------------------

    [Fact]
    public void A_read_says_how_many_lines_and_its_detail_is_the_path_inside_the_folder()
    {
        var step = OnlyStep([
            Tool("t1", "Read", Input(new { file_path = @"C:\work\app\src\Dock.cs" })),
            Result("t1", """{"type":"text","file":{"filePath":"C:\\work\\app\\src\\Dock.cs","content":"whole file","numLines":260,"startLine":1,"totalLines":260}}"""),
        ]);

        Assert.Equal("Read", step.Tool);
        Assert.Equal(@"src\Dock.cs", step.Detail);
        Assert.Equal("260 lines", step.Result);
        Assert.Equal("", step.Output);
    }

    [Fact]
    public void A_path_outside_the_folder_stays_whole() =>
        Assert.Equal(@"D:\other\x.txt", OnlyStep([Tool("t1", "Read", Input(new { file_path = @"D:\other\x.txt" }))]).Detail);

    [Fact]
    public void An_edit_counts_its_added_and_removed_lines_and_keeps_the_diff()
    {
        var step = OnlyStep([
            Tool("t1", "Edit", Input(new { file_path = @"C:\work\app\a.cs", old_string = "x", new_string = "y" })),
            Result("t1", """{"filePath":"a.cs","structuredPatch":[{"oldStart":3,"oldLines":2,"newStart":3,"newLines":3,"lines":[" keep","-old one","+new one","+new two"]}]}"""),
        ]);

        Assert.Equal("+2 −1", step.Result);
        Assert.Equal(" keep\n-old one\n+new one\n+new two", step.Output);
        Assert.Equal(0, step.More);
    }

    [Fact]
    public void A_created_file_says_how_many_lines_were_written()
    {
        var step = OnlyStep([
            Tool("t1", "Write", Input(new { file_path = @"C:\work\app\new.txt", content = "a\nb\nc\n" })),
            Result("t1", """{"type":"create","filePath":"new.txt","content":"a\nb\nc\n","structuredPatch":[]}"""),
        ]);

        Assert.Equal("3 lines written", step.Result);
    }

    // A command's verdict is its last line; the terminal's block is its first lines, with the rest counted.
    [Fact]
    public void A_command_shows_its_last_line_in_the_chat_and_its_first_lines_in_the_terminal()
    {
        var output = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"line {i}")) + "\nPassed! - Failed: 0, Passed: 980\n";
        var step = OnlyStep([
            Tool("t1", "Bash", Input(new { command = "cd x && dotnet test\nsecond line" })),
            Result("t1", Input(new { stdout = output, stderr = "", interrupted = false })),
        ]);

        Assert.Equal("cd x && dotnet test", step.Detail);
        Assert.Equal("Passed! - Failed: 0, Passed: 980", step.Result);
        Assert.Equal(OutputLines, step.Output.Split('\n').Length);
        Assert.StartsWith("line 1\nline 2", step.Output);
        Assert.Equal(13 - OutputLines, step.More);
    }

    [Fact]
    public void A_command_with_no_output_says_so() =>
        Assert.Equal("no output", OnlyStep([
            Tool("t1", "Bash", Input(new { command = "git fetch" })),
            Result("t1", Input(new { stdout = "", stderr = "", interrupted = false })),
        ]).Result);

    // Claude Code opens a failed command's text with "Exit code N"; the line after it says what went wrong.
    [Fact]
    public void A_failed_step_shows_its_error_and_not_the_exit_code()
    {
        var step = OnlyStep([
            Tool("t1", "Bash", Input(new { command = "dotnet build" })),
            Result("t1", J("Error: Exit code 1"), "Exit code 1\nerror CS0103: The name 'turn' does not exist\nmore", error: true),
        ]);

        Assert.True(step.Failed);
        Assert.Equal("error CS0103: The name 'turn' does not exist", step.Result);
        Assert.Equal("Exit code 1\nerror CS0103: The name 'turn' does not exist\nmore", step.Output);
    }

    [Fact]
    public void A_search_counts_files_or_lines_and_a_subagent_its_tool_uses()
    {
        Assert.Equal("3 files", OnlyStep([
            Tool("t1", "Grep", Input(new { pattern = "class Dock" })),
            Result("t1", """{"mode":"files_with_matches","numFiles":3,"filenames":["a","b","c"],"numLines":0}"""),
        ]).Result);
        Assert.Equal("Done · 4 tool uses · 25 s", OnlyStep([
            Tool("t1", "Agent", Input(new { description = "Find the bug" })),
            Result("t1", """{"status":"completed","totalToolUseCount":4,"totalDurationMs":25732,"totalTokens":45241}"""),
        ]).Result);
    }

    // A tool this does not know: the result's own text, first line for the chat.
    [Fact]
    public void An_unknown_tool_shows_the_first_line_of_its_result() =>
        Assert.Equal("Fetched the page", OnlyStep([
            Tool("t1", "mcp__site__fetch", "{}"),
            Result("t1", J("plain"), "\n\nFetched the page\nmore"),
        ]).Result);

    // The secret filter that covers labels covers what a step printed too.
    [Fact]
    public void A_secret_in_a_commands_output_is_masked()
    {
        var step = OnlyStep([
            Tool("t1", "Bash", Input(new { command = "cat .env" })),
            Result("t1", Input(new { stdout = "API_TOKEN=abc123secret\n", stderr = "", interrupted = false })),
        ]);

        Assert.DoesNotContain("abc123secret", step.Output);
        Assert.DoesNotContain("abc123secret", step.Result);
    }

    // ---- the turn ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_prompt_starts_a_turn_and_end_turn_ends_it()
    {
        var working = ProgressOf(Human("Go"), Tool("t1", "Bash", Input(new { command = "ls" })));
        Assert.True(working.Working);
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:04:05Z"), working.Since.Value);

        var ended = ProgressOf(Human("Go"), Tool("t1", "Bash", Input(new { command = "ls" })), Result("t1", "{}"), Said("Done", "end_turn"));
        Assert.False(ended.Working);
    }

    // One reply is several lines with the same message id and usage: it counts once, and a new turn starts from zero.
    [Fact]
    public void Tokens_count_each_message_once_and_start_again_with_a_new_turn()
    {
        var progress = ProgressOf(
            Human("Go"),
            Said("part one", "tool_use", "m1", 40), Said("part two", "tool_use", "m1", 40),
            Tool("t1", "Bash", Input(new { command = "ls" }), tokens: 7));
        Assert.Equal(47, progress.OutputTokens);

        var next = ProgressOf(Human("Go"), Said("one", "end_turn", "m1", 40), Human("Again", "2026-01-02T04:00:00Z"), Said("two", null!, "m2", 3));
        Assert.True(next.Working);
        Assert.Equal(3, next.OutputTokens);
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T04:00:00Z"), next.Since.Value);
    }

    // A reader that starts mid-turn (a big file's tail) learns the turn from the first tool result it meets.
    [Fact]
    public void A_tool_result_means_the_turn_is_under_way() =>
        Assert.True(ProgressOf(Tool("t1", "Bash", Input(new { command = "ls" })), Result("t1", "{}")).Working);

    [Fact]
    public void An_esc_ends_the_turn_and_a_slash_command_starts_none()
    {
        Assert.False(ProgressOf(Human("Go"), Human("[Request interrupted by user for tool use]")).Working);
        Assert.False(ProgressOf(Human("<command-name>/compact</command-name>")).Working);
    }

    [Fact]
    public void An_api_error_ends_the_turn()
    {
        const string error = """{"type":"assistant","uuid":"e1","isApiErrorMessage":true,"message":{"id":"m5","model":"<synthetic>","content":[{"type":"text","text":"API Error: overloaded"}]}}""";
        Assert.False(ProgressOf(Human("Go"), error).Working);
    }

    // The review of task e89c5fa8: a compaction by hand writes its summary as a user line, and no reply follows it.
    [Fact]
    public void A_compaction_summary_starts_no_turn()
    {
        const string summary = """{"type":"user","uuid":"s1","isCompactSummary":true,"timestamp":"2026-01-02T03:05:00Z","message":{"role":"user","content":"This session is being continued from a previous conversation."}}""";
        Assert.False(ProgressOf(Human("Go"), Said("Done", "end_turn"), summary).Working);
    }

    // Claude Code's own lines written in place of a reply: a limit reached, "No response requested."
    [Fact]
    public void A_synthetic_line_ends_the_turn()
    {
        const string limit = """{"type":"assistant","uuid":"l1","timestamp":"2026-01-02T03:04:06Z","message":{"id":"m9","model":"<synthetic>","stop_reason":"stop_sequence","content":[{"type":"text","text":"You've hit your limit"}]}}""";
        Assert.False(ProgressOf(Human("Go"), limit).Working);
    }

    // ---- held by the usage limit (task c068d020) ---------------------------------------------------------------------
    //
    // The limit's error in the shape measured on 2026-12-08 (Claude Code 2.1.339): an API error line naming its reset in
    // apiErrorParams.rate_limit_info.resetsAt. Ids, times and words made up.

    static string LimitError(string at = "2026-01-02T03:04:06Z") =>
        $$$"""{"type":"assistant","uuid":{{{J("l-" + at)}}},"timestamp":{{{J(at)}}},"isApiErrorMessage":true,"error":"rate_limit","apiErrorParams":{"rate_limit_info":{"status":"rejected","resetsAt":1767330000}},"message":{"id":{{{J("lm-" + at)}}},"model":"<synthetic>","stop_reason":"stop_sequence","content":[{"type":"text","text":"You've hit your 5-hour limit"}]}}""";

    static string Reply(string text, string at) =>
        $$$"""{"type":"assistant","uuid":{{{J("a-" + text)}}},"timestamp":{{{J(at)}}},"message":{"id":{{{J("m-" + text)}}},"model":"claude-test","stop_reason":"end_turn","usage":{"output_tokens":3},"content":[{"type":"text","text":{{{J(text)}}}}]}}""";

    // The case in the screenshot: a subagent's report written right after the limit's error starts a turn Claude Code
    // never sends, so the page must not say "Working" under the limit's message.
    [Fact]
    public void A_report_written_after_a_limit_stop_is_not_work() =>
        Assert.False(ProgressOf(Human("Go"), LimitError(), Notification("a1", "completed", "2026-01-02T03:04:07Z")).Working);

    [Fact]
    public void A_prompt_after_a_limit_stop_is_not_work_until_the_api_answers()
    {
        Assert.False(ProgressOf(Human("Go"), LimitError(), Human("Carry on", "2026-01-02T03:30:00Z")).Working);
        // Refused again: still held.
        Assert.False(ProgressOf(Human("Go"), LimitError(), Human("Carry on", "2026-01-02T03:30:00Z"), LimitError("2026-01-02T03:30:01Z")).Working);
    }

    [Fact]
    public void A_reply_after_a_limit_stop_shows_the_turn_again() =>
        Assert.True(ProgressOf(Human("Go"), LimitError(),
            Human("Carry on", "2026-01-02T05:00:00Z"),
            Tool("t1", "Read", Input(new { file_path = @"C:\work\app\a.cs" }), at: "2026-01-02T05:00:04Z")).Working);

    // The review of task c068d020: the turn the wake starts is timed from the wake, not from the report the hold hid.
    [Fact]
    public void A_wake_after_a_held_report_times_the_turn_from_the_wake()
    {
        var progress = ProgressOf(Human("Go"), LimitError(), Notification("a1", "completed", "2026-01-02T03:04:07Z"),
            Human("Carry on", "2026-01-02T03:45:00Z"),
            Tool("t1", "Read", Input(new { file_path = @"C:\work\app\a.cs" }), at: "2026-01-02T03:45:04Z"));

        Assert.True(progress.Working);
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:45:00Z"), progress.Since.Value);
    }

    // Claude Code re-appends earlier lines: an old reply copied after the limit's error does not lift the hold, and an old
    // limit error copied after a later reply does not bring it back.
    [Fact]
    public void Copies_of_older_lines_leave_the_hold_as_it_is()
    {
        Assert.False(ProgressOf(Human("Go"), LimitError("2026-01-02T03:04:06Z"), Reply("Old", "2026-01-02T03:00:00Z"),
            Notification("a1", "completed", "2026-01-02T03:04:07Z")).Working);
        Assert.True(ProgressOf(Human("Go"), LimitError("2026-01-02T03:04:06Z"),
            Human("Carry on", "2026-01-02T05:00:00Z"),
            Tool("t1", "Read", Input(new { file_path = @"C:\work\app\a.cs" }), at: "2026-01-02T05:00:04Z"),
            LimitError("2026-01-02T03:04:06Z")).Working);
    }

    // An error that is not the limit's (an overloaded server) means the API answers: the next prompt is work at once.
    [Fact]
    public void An_error_of_another_kind_holds_nothing()
    {
        const string overloaded = """{"type":"assistant","uuid":"e1","timestamp":"2026-01-02T03:04:06Z","isApiErrorMessage":true,"message":{"id":"m5","model":"<synthetic>","content":[{"type":"text","text":"API Error: overloaded"}]}}""";
        Assert.True(ProgressOf(Human("Go"), overloaded, Human("Again", "2026-01-02T03:05:00Z")).Working);
    }

    // An old end line written again later carries its old time: it must not end the turn under way.
    [Fact]
    public void A_copy_of_an_earlier_end_line_leaves_the_turn_alone() =>
        Assert.True(ProgressOf(Human("Go", "2026-01-02T03:10:00Z"), Said("Old reply", "end_turn")).Working);

    [Fact]
    public void Only_a_stop_hooks_own_feedback_starts_a_turn()
    {
        static string Meta(string text) =>
            $$$"""{"type":"user","uuid":{{{J("m-" + text)}}},"isMeta":true,"timestamp":"2026-01-02T03:05:00Z","message":{"role":"user","content":{{{J(text)}}}}}""";

        Assert.True(ProgressOf(Human("Go"), Said("Done", "end_turn"), Meta("Stop hook feedback:\nCarry on")).Working);
        Assert.False(ProgressOf(Human("Go"), Said("Done", "end_turn"), Meta("# A skill\nIt explains what a Stop hook does.")).Working);
    }

    // ---- the to-do list ----------------------------------------------------------------------------------------------

    [Fact]
    public void A_list_finished_in_an_earlier_turn_is_gone_when_the_next_turn_starts()
    {
        var todos = Input(new { todos = new[] { new { content = "Read", status = "completed", activeForm = "Reading" } } });
        var progress = ProgressOf(Human("Go"), Tool("t1", "TodoWrite", todos), Said("Done", "end_turn"), Human("A quick question", "2026-01-02T03:05:00Z"));

        Assert.True(progress.Working);
        Assert.Empty(progress.Plan);
    }

    [Fact]
    public void A_full_list_makes_room_by_dropping_what_is_done()
    {
        var lines = Enumerable.Range(1, 50).SelectMany(i => new[]
        {
            Tool($"c{i}", "TaskCreate", Input(new { subject = $"Item {i}" })),
            Result($"c{i}", $$$"""{"task":{"id":"{{{i}}}"}}"""),
            Tool($"u{i}", "TaskUpdate", Input(new { taskId = $"{i}", status = "completed" })),
        }).Append(Tool("c51", "TaskCreate", Input(new { subject = "Item 51" }))).ToArray();

        Assert.Equal([new PlanItem("Item 51", PlanState.Pending)], ProgressOf(lines).Plan);
    }

    [Fact]
    public void TodoWrite_replaces_the_whole_list()
    {
        static string Todos(params (string Content, string Status)[] todos) =>
            Input(new { todos = todos.Select(t => new { content = t.Content, status = t.Status, activeForm = t.Content + "ing" }) });

        var plan = ProgressOf(
            Tool("t1", "TodoWrite", Todos(("Read", "in_progress"), ("Write", "pending"))),
            Tool("t2", "TodoWrite", Todos(("Read", "completed"), ("Write", "in_progress"), ("Test", "pending")))).Plan;

        Assert.Equal([new PlanItem("Read", PlanState.Done), new PlanItem("Write", PlanState.Active), new PlanItem("Test", PlanState.Pending)], plan);
    }

    [Fact]
    public void TaskCreate_adds_an_item_that_TaskUpdate_moves_by_the_id_its_result_gave()
    {
        var plan = ProgressOf(
            Tool("c1", "TaskCreate", Input(new { subject = "Gather", description = "d", activeForm = "Gathering" })),
            Result("c1", """{"task":{"id":"1","subject":"Gather"}}""", "Task #1 created"),
            Tool("c2", "TaskCreate", Input(new { subject = "Publish", description = "d", activeForm = "Publishing" })),
            Result("c2", """{"task":{"id":"2","subject":"Publish"}}""", "Task #2 created"),
            Tool("u1", "TaskUpdate", Input(new { taskId = "1", status = "completed" })),
            Tool("u2", "TaskUpdate", Input(new { taskId = "2", status = "in_progress" }))).Plan;

        Assert.Equal([new PlanItem("Gather", PlanState.Done), new PlanItem("Publish", PlanState.Active)], plan);

        var deleted = ProgressOf(
            Tool("c1", "TaskCreate", Input(new { subject = "Gather" })),
            Result("c1", """{"task":{"id":"1","subject":"Gather"}}"""),
            Tool("u1", "TaskUpdate", Input(new { taskId = "1", status = "deleted" }))).Plan;
        Assert.Empty(deleted);
    }

    // ---- the reader --------------------------------------------------------------------------------------------------

    // Claude Code writes its transcripts without a byte-order mark.
    static readonly UTF8Encoding NoMark = new(false);

    [Fact]
    public void The_reader_hands_the_progress_with_every_read()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"chat-progress-{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllText(path, Human("Go") + "\n", NoMark);
            var reader = new ClaudeChatReader();
            Assert.True(reader.Read(path).Progress.Working);
            // Nothing new: the same progress again.
            Assert.True(reader.Read(path).Progress.Working);
            File.AppendAllText(path, Said("Done", "end_turn") + "\n", NoMark);
            Assert.False(reader.Read(path).Progress.Working);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- what runs in the background (task de58043b) ----------------------------------------------------------------
    //
    // Lines in the shapes measured on 2026-12-01 (ClaudeChat.Lane's comment on the background); ids and words made up.

    static string Report(string id, string status, string result = "done") =>
        $"<task-notification>\n<task-id>{id}</task-id>\n<tool-use-id>toolu_x</tool-use-id>\n<status>{status}</status>\n<summary>Agent \"x\" finished</summary>\n<result>{result}</result>\n</task-notification>";

    // The report taken as a prompt: a user line from a task-notification.
    static string Notification(string id, string status, string at = "2026-01-02T03:10:08Z") =>
        $$$"""{"type":"user","uuid":{{{J("n-" + id + status)}}},"timestamp":{{{J(at)}}},"origin":{"kind":"task-notification"},"message":{"role":"user","content":{{{J(Report(id, status, "done at " + at))}}}}}""";

    // The report as it arrives, before Claude takes it.
    static string Queued(string id, string status) =>
        $$$"""{"type":"queue-operation","operation":"enqueue","timestamp":"2026-01-02T03:09:00Z","content":{{{J(Report(id, status))}}}}""";

    static string TurnDuration(int? pending, string at = "2026-01-02T03:05:00Z") =>
        $$$"""{"type":"system","subtype":"turn_duration","durationMs":1000,"timestamp":{{{J(at)}}}{{{(pending is { } p ? $",\"pendingBackgroundAgentCount\":{p}" : "")}}}}""";

    static string SessionStart(string source, string at = "2026-01-02T03:20:00Z") =>
        $$$"""{"type":"attachment","uuid":{{{J("s-" + source + at)}}},"timestamp":{{{J(at)}}},"attachment":{"type":"hook_success","hookName":"SessionStart:{{{source}}}","hookEvent":"SessionStart"}}""";

    static string[] AgentLaunch(string toolId, string agentId, string description = "Build and test") =>
    [
        Tool(toolId, "Agent", Input(new { description, prompt = "p", run_in_background = true })),
        Result(toolId, $$$"""{"isAsync":true,"status":"async_launched","agentId":{{{J(agentId)}}},"description":{{{J(description)}}},"resolvedModel":"claude-sonnet-5-5"}""", "Async agent launched successfully."),
    ];

    static string[] CommandLaunch(string toolId, string taskId, string command = "dotnet test") =>
    [
        Tool(toolId, "Bash", Input(new { command, run_in_background = true })),
        Result(toolId, $$$"""{"stdout":"","stderr":"","interrupted":false,"backgroundTaskId":{{{J(taskId)}}}}""", "Command running in background"),
    ];

    static ChatStep StepOf(IEnumerable<string> lines, string id) =>
        ClaudeChat.Parse(lines).OfType<ChatSteps>().SelectMany(r => r.Steps).Single(s => s.Id == id);

    [Fact]
    public void A_subagent_launched_into_the_background_runs_until_its_report_comes()
    {
        string[] launched = [Human("Go"), .. AgentLaunch("t1", "agent1"), Said("I'll wait for the tests", "end_turn")];

        var running = Assert.Single(ProgressOf(launched).Background);
        Assert.Equal(new BackgroundJob("agent1", BackgroundKind.Agent, "Build and test", DateTimeOffset.Parse("2026-01-02T03:04:08Z")) { Model = "Sonnet" }, running);
        Assert.False(ProgressOf(launched).Working);
        Assert.Equal("in the background", StepOf(launched, "t1").Result);

        string[] reported = [.. launched, Notification("agent1", "completed")];
        Assert.Empty(ProgressOf(reported).Background);
        Assert.Equal("finished after 6 m 0 s", StepOf(reported, "t1").Result);
    }

    [Fact]
    public void A_report_ends_its_job_as_it_arrives_in_the_queue() =>
        Assert.Empty(ProgressOf([Human("Go"), .. AgentLaunch("t1", "agent1"), Queued("agent1", "completed")]).Background);

    [Fact]
    public void A_background_command_is_kept_too_and_a_killed_one_reads_stopped()
    {
        string[] launched = [Human("Go"), .. CommandLaunch("t1", "bash1")];
        var job = Assert.Single(ProgressOf(launched).Background);
        Assert.Equal((BackgroundKind.Command, "dotnet test"), (job.Kind, job.Label));

        string[] killed = [.. launched, Notification("bash1", "killed")];
        Assert.Empty(ProgressOf(killed).Background);
        Assert.Equal("stopped", StepOf(killed, "t1").Result);
    }

    [Fact]
    public void A_failed_subagent_marks_its_step_failed()
    {
        var step = StepOf([Human("Go"), .. AgentLaunch("t1", "agent1"), Notification("agent1", "failed")], "t1");
        Assert.True(step.Failed);
        Assert.Equal("failed", step.Result);
    }

    // Claude Code's own count at a turn's end: none pending ends every subagent (not the commands it does not count), and a
    // count above none changes nothing.
    [Fact]
    public void A_turn_end_with_no_subagent_pending_ends_the_subagents_only()
    {
        string[] lines = [Human("Go"), .. AgentLaunch("t1", "agent1"), .. CommandLaunch("t2", "bash1")];

        Assert.Equal(2, ProgressOf([.. lines, TurnDuration(1)]).Background.Count);
        var left = Assert.Single(ProgressOf([.. lines, TurnDuration(null)]).Background);
        Assert.Equal("bash1", left.Id);
        Assert.Equal("finished", StepOf([.. lines, TurnDuration(null)], "t1").Result);
    }

    // A copy of an old turn's end, written again later, is older than the subagent and does not end it.
    [Fact]
    public void An_old_turn_end_does_not_end_a_subagent_launched_after_it() =>
        Assert.Single(ProgressOf([Human("Go"), .. AgentLaunch("t1", "agent1"), TurnDuration(null, at: "2026-01-02T03:00:00Z")]).Background);

    [Fact]
    public void A_message_to_a_finished_subagent_starts_it_again()
    {
        string[] lines =
        [
            Human("Go"), .. AgentLaunch("t1", "agent1"), Notification("agent1", "completed"),
            Tool("t2", "SendMessage", Input(new { to = "agent1", message = "again" }), at: "2026-01-02T03:20:00Z"),
        ];
        var job = Assert.Single(ProgressOf(lines).Background);
        Assert.Equal("agent1", job.Id);
        Assert.Equal("in the background", StepOf(lines, "t1").Result);
        // A message to a name that never ran is not a subagent of this session.
        Assert.Empty(ProgressOf([Human("Go"), Tool("t3", "SendMessage", Input(new { to = "someone", message = "hi" }))]).Background);
    }

    [Fact]
    public void A_new_process_ends_everything_the_old_one_ran_but_a_compaction_does_not()
    {
        string[] lines = [Human("Go"), .. AgentLaunch("t1", "agent1"), .. CommandLaunch("t2", "bash1")];

        Assert.Equal(2, ProgressOf([.. lines, SessionStart("compact")]).Background.Count);
        Assert.Empty(ProgressOf([.. lines, SessionStart("resume")]).Background);
        Assert.Empty(ProgressOf([.. lines, SessionStart("startup")]).Background);
        Assert.Equal("ended with the session", StepOf([.. lines, SessionStart("resume")], "t2").Result);
    }

    [Fact]
    public void A_monitor_carries_when_it_times_out_unless_it_is_persistent()
    {
        string Launch(bool persistent) => Result("t1", $$$"""{"taskId":"mon1","timeoutMs":60000,"persistent":{{{(persistent ? "true" : "false")}}}}""", "Monitor started");
        var tool = Tool("t1", "Monitor", Input(new { description = "PR 12 checks", command = "gh pr checks 12", timeout_ms = 60000 }));

        var timed = Assert.Single(ProgressOf(Human("Go"), tool, Launch(false)).Background);
        Assert.Equal((BackgroundKind.Monitor, "PR 12 checks"), (timed.Kind, timed.Label));
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:05:08Z"), timed.Until.Value);
        Assert.True(Assert.Single(ProgressOf(Human("Go"), tool, Launch(true)).Background).Until.HasNoValue);
    }

    // ---- old lines written again (the review of task de58043b) ----

    // A copy of an old SendMessage (a step already kept) does not start the finished subagent again.
    [Fact]
    public void A_copy_of_an_old_message_starts_nothing()
    {
        var message = Tool("t2", "SendMessage", Input(new { to = "agent1", message = "again" }), at: "2026-01-02T03:20:00Z");
        string[] lines =
        [
            Human("Go"), .. AgentLaunch("t1", "agent1"), Notification("agent1", "completed", "2026-01-02T03:05:00Z"),
            message, Notification("agent1", "completed", "2026-01-02T03:25:00Z"), message,
        ];
        Assert.Empty(ProgressOf(lines).Background);
    }

    // A copy of the launch result for a job that has ended neither brings it back nor loses how it ended.
    [Fact]
    public void A_copy_of_an_ended_launch_brings_nothing_back()
    {
        var launch = CommandLaunch("t1", "bash1");
        string[] lines = [Human("Go"), .. launch, Notification("bash1", "completed"), launch[1]];
        Assert.Empty(ProgressOf(lines).Background);
        Assert.Equal("finished after 6 m 0 s", StepOf(lines, "t1").Result);
    }

    // After a restart, a copy of the first run's report (older than the restart) does not end the second run.
    [Fact]
    public void An_old_report_does_not_end_a_restarted_subagent()
    {
        string[] lines =
        [
            Human("Go"), .. AgentLaunch("t1", "agent1"), Notification("agent1", "completed", "2026-01-02T03:05:00Z"),
            Tool("t2", "SendMessage", Input(new { to = "agent1", message = "again" }), at: "2026-01-02T03:20:00Z"),
            Notification("agent1", "completed", "2026-01-02T03:05:00Z"),
        ];
        Assert.Single(ProgressOf(lines).Background);
    }

    // Every report comes twice (queue, then prompt): the second copy does not stretch "finished after".
    [Fact]
    public void The_second_copy_of_a_report_keeps_the_first_ones_words()
    {
        string[] lines =
        [
            Human("Go"), .. AgentLaunch("t1", "agent1"),
            Notification("agent1", "completed", "2026-01-02T03:06:08Z"), Notification("agent1", "completed", "2026-01-02T03:30:08Z"),
        ];
        Assert.Equal("finished after 2 m 0 s", StepOf(lines, "t1").Result);
    }

    // A subagent a turn's end took as finished still gets the words of its own report, a failure included.
    [Fact]
    public void A_report_after_the_turns_count_says_how_it_really_ended()
    {
        var step = StepOf([Human("Go"), .. AgentLaunch("t1", "agent1"), TurnDuration(null), Notification("agent1", "failed")], "t1");
        Assert.Equal(("failed", true), (step.Result, step.Failed));
    }

    // A Monitor's timeout that is not a number is no timeout, and the line does not stop the chat.
    [Fact]
    public void A_monitor_with_a_timeout_that_is_not_a_number_has_none()
    {
        var job = Assert.Single(ProgressOf(
            Human("Go"),
            Tool("t1", "Monitor", Input(new { description = "watch" })),
            Result("t1", """{"taskId":"mon1","timeoutMs":null,"persistent":false}""", "Monitor started")).Background);
        Assert.True(job.Until.HasNoValue);
    }

    // The second review's shapes: for many jobs the only copy of the report is a queued_command whose commandMode is
    // "task-notification" (not "prompt"), and a job Claude stops with TaskStop gets no report at all.
    [Fact]
    public void A_report_queued_as_a_task_notification_command_ends_its_job()
    {
        var queued = """{"type":"attachment","uuid":"q1","timestamp":"2026-01-02T03:09:00Z","attachment":{"type":"queued_command","commandMode":"task-notification","prompt":"""
            + J(Report("bash1", "completed")) + ""","origin":{"kind":"task-notification"}}}""";
        string[] lines = [Human("Go"), .. CommandLaunch("t1", "bash1"), queued];
        Assert.Empty(ProgressOf(lines).Background);
        // It is a report, not the owner's words: no message appears for it.
        Assert.DoesNotContain(ClaudeChat.Parse(lines).OfType<ChatMessage>(), m => m.Text.Contains("task-notification", StringComparison.Ordinal));
    }

    [Fact]
    public void A_job_claude_stops_with_task_stop_ends_there()
    {
        string[] lines =
        [
            Human("Go"), .. CommandLaunch("t1", "bash1"),
            Tool("t2", "TaskStop", Input(new { task_id = "bash1" })),
            Result("t2", """{"message":"Successfully stopped task: bash1","task_id":"bash1","task_type":"local_bash"}""", "stopped"),
        ];
        Assert.Empty(ProgressOf(lines).Background);
        Assert.Equal("stopped", StepOf(lines, "t1").Result);
    }

    // Words that merely mention a report are not one: only a text that IS a <task-notification> ends a job.
    [Fact]
    public void A_prompt_that_quotes_a_report_ends_nothing() =>
        Assert.Single(ProgressOf([Human("Go"), .. AgentLaunch("t1", "agent1"), Human("look: " + Report("agent1", "completed"), "2026-01-02T03:06:00Z")]).Background);

    // The subagent's own file sits beside the session's: <folder>/<session>/subagents/agent-<id>.jsonl, all sidechain lines.
    static string Sidechain(string line) => line.Replace("{\"type\":", "{\"isSidechain\":true,\"type\":", StringComparison.Ordinal);

    [Fact]
    public void The_reader_adds_each_running_subagents_steps_and_the_one_under_way()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"chat-agents-{Guid.NewGuid():N}");
        var path = System.IO.Path.Combine(folder, "session1.jsonl");
        var own = System.IO.Path.Combine(folder, "session1", "subagents", "agent-agent1.jsonl");
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(own)!);
            File.WriteAllText(path, string.Join("\n", [Human("Go"), .. AgentLaunch("t1", "agent1"), Said("Waiting", "end_turn")]) + "\n", NoMark);
            var reader = new ClaudeChatReader();

            // No file of its own yet: it is starting.
            var first = Assert.Single(reader.Read(path).Progress.Background);
            Assert.Equal((0, (ChatStep?)null), (first.Steps, first.Doing));

            // The subagent works while the session's own file stands still: the read still counts as a change.
            File.WriteAllText(own, string.Join("\n",
                Sidechain(Human("Build and test")),
                Sidechain(Tool("s1", "Bash", Input(new { command = "dotnet build" }))),
                Sidechain(Result("s1", """{"stdout":"Build succeeded.","stderr":"","interrupted":false}""")),
                Sidechain(Tool("s2", "Bash", Input(new { command = "dotnet test" })))) + "\n", NoMark);
            var update = reader.Read(path);
            Assert.True(update.Changed);
            var job = Assert.Single(update.Progress.Background);
            Assert.Equal(2, job.Steps);
            Assert.Equal("dotnet test", job.Doing?.Label);

            // Nothing new anywhere: no change.
            Assert.False(reader.Read(path).Changed);

            // Its report ends it, and its file is not read again.
            File.AppendAllText(path, Notification("agent1", "completed") + "\n", NoMark);
            Assert.Empty(reader.Read(path).Progress.Background);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Deskbar task a4094a85: the session poll's reader lists the running jobs without reading the subagents' own files.
    [Fact]
    public void A_reader_not_following_subagents_still_lists_background_jobs()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"chat-agents-{Guid.NewGuid():N}");
        var path = System.IO.Path.Combine(folder, "session1.jsonl");
        var own = System.IO.Path.Combine(folder, "session1", "subagents", "agent-agent1.jsonl");
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(own)!);
            File.WriteAllText(path, string.Join("\n", [Human("Go"), .. AgentLaunch("t1", "agent1"), Said("Waiting", "end_turn")]) + "\n", NoMark);
            File.WriteAllText(own, string.Join("\n",
                Sidechain(Human("Build and test")),
                Sidechain(Tool("s1", "Bash", Input(new { command = "dotnet build" })))) + "\n", NoMark);

            var job = Assert.Single(new ClaudeChatReader(maxItems: 1, followSubagents: false).Read(path).Progress.Background);

            Assert.Equal(("agent1", BackgroundKind.Agent, 0), (job.Id, job.Kind, job.Steps));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Deskbar task a4094a85: a reader that began after a subagent's launch (the tail) never saw it, so a SendMessage that
    // starts it again is known by its own result's resumedAgentId (measured 2026-12-12), and the subagent runs until it
    // reports. A message whose result resumed nothing starts nothing.
    [Fact]
    public void A_subagent_started_again_whose_launch_was_not_read_runs_until_its_report()
    {
        string[] resumed =
        [
            Human("Go"),
            Tool("t2", "SendMessage", Input(new { to = "agent1", message = "build it" }), at: "2026-01-02T03:20:00Z"),
            Result("t2", """{"success":true,"message":"Agent resumed","resumedAgentId":"agent1","revivedAgentId":"agent1"}""", "Resumed."),
            Said("Waiting for it", "end_turn"),
        ];

        var job = Assert.Single(ProgressOf(resumed).Background);
        Assert.Equal(("agent1", BackgroundKind.Agent), (job.Id, job.Kind));
        Assert.Empty(ProgressOf([.. resumed, Notification("agent1", "completed", at: "2026-01-02T03:40:00Z")]).Background);
        Assert.Empty(ProgressOf([Human("Go"), Tool("t3", "SendMessage", Input(new { to = "peer", message = "hi" })), Result("t3", """{"success":true}""")]).Background);
    }

    // A known subagent started again is Messaged's: its SendMessage result adds no second job.
    [Fact]
    public void A_known_subagent_started_again_is_one_job()
    {
        string[] lines =
        [
            Human("Go"), .. AgentLaunch("t1", "agent1"), Notification("agent1", "completed"),
            Tool("t2", "SendMessage", Input(new { to = "agent1", message = "again" }), at: "2026-01-02T03:20:00Z"),
            Result("t2", """{"success":true,"resumedAgentId":"agent1"}""", "Resumed."),
        ];

        var job = Assert.Single(ProgressOf(lines).Background);
        Assert.Equal("agent1", job.Id);
        Assert.Equal("in the background", StepOf(lines, "t1").Result);
    }

    // ---- when a comment reached the session (Deskbar task 9c1884f5) ---------------------------------------------------

    // The four shapes of a delivery, as measured on 2026-12-16 (ChatBuilder.TakesComment): a Stop hook's wake, a resume's
    // prompt, a mid-turn hook's added context and a prompt queued during a turn. All made up.
    static string Woken(string at) =>
        $$$"""{"type":"user","uuid":"w-{{{at}}}","timestamp":{{{J(at)}}},"origin":{"kind":"task-notification"},"message":{"role":"user","content":{{{J("<task-notification><summary>Deskbar woke this session</summary></task-notification> Stop hook blocking error: Deskbar: the user commented on your task 1234 \"title\": words")}}}}}""";

    static string HookContext(string type, string at) =>
        $$$"""{"type":"attachment","uuid":"h-{{{at}}}","timestamp":{{{J(at)}}},"attachment":{"type":{{{J(type)}}},"content":["Deskbar: the user commented on your task 1234 \"title\": words"],"hookName":"PostToolUse:Bash"}}""";

    static string Queued(string at) =>
        $$$"""{"type":"attachment","uuid":"q-{{{at}}}","timestamp":{{{J(at)}}},"attachment":{"type":"queued_command","commandMode":"task-notification","prompt":"Deskbar: the manager (the session coordinating the user's tasks) commented on your task 1234: words"}}""";

    [Fact]
    public void Every_shape_of_a_delivered_comment_is_recorded_with_its_time()
    {
        var taken = ProgressOf(
            Woken("2026-01-02T03:04:01Z"),
            Human("Deskbar: the user commented on your task 1234 \"title\": words", "2026-01-02T03:04:02Z"),
            HookContext("hook_additional_context", "2026-01-02T03:04:03Z"),
            Queued("2026-01-02T03:04:04Z")).CommentsTaken;

        Assert.Equal([1, 2, 3, 4], taken.Select(take => take.At.Second));
        Assert.All(taken, take => Assert.Contains("words", take.Text));
    }

    // A tool's result that prints the words (a grep over Deskbar's own sources), the hook's hook_success copy and Claude
    // quoting them are not deliveries, and neither is a prompt without them.
    [Fact]
    public void Words_that_only_mention_a_comment_are_not_a_delivery() =>
        Assert.Empty(ProgressOf(
            Human("Go on"),
            Tool("t1", "Bash", Input(new { command = "grep commented" })),
            Result("t1", "{}", content: "const string UserCommentOpening = \"Deskbar: the user commented on your task \";"),
            HookContext("hook_success", "2026-01-02T03:04:09Z"),
            Said("> Deskbar: the user commented on your task 1234", "end_turn"),
            Compacted("2026-01-02T03:04:10Z")).CommentsTaken);

    // A compaction's summary quotes earlier comments word for word (review finding 3).
    static string Compacted(string at) =>
        $$$"""{"type":"user","uuid":"c-{{{at}}}","timestamp":{{{J(at)}}},"isCompactSummary":true,"message":{"role":"user","content":{{{J("Summary: Deskbar: the user commented on your task 1234 \"title\": words")}}}}}""";

    // The page's match (CommentTake.TakenAt): the delivery that holds the comment's words, whatever its whitespace, within
    // two minutes before the posting (another PC's clock) and before the mark.
    [Fact]
    public void A_comment_is_matched_to_the_delivery_holding_its_words()
    {
        var posted = new DateTimeOffset(2026, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var takes = new[]
        {
            new CommentTake(posted.AddSeconds(-1), CommentTake.Normalized("Deskbar: the user commented on your task 1: first\n\nline two")),
            new CommentTake(posted.AddSeconds(3), CommentTake.Normalized("Deskbar: the user commented on your task 1: other")),
        };

        Assert.Equal(posted.AddSeconds(-1), ClaudeChat_TakenAt(takes, "first  line\ntwo", posted, posted.AddSeconds(30)));
        Assert.Null(ClaudeChat_TakenAt(takes, "missing", posted, posted.AddSeconds(30)));
        Assert.Null(ClaudeChat_TakenAt(takes, "other", posted, posted.AddSeconds(2)));
        Assert.Null(ClaudeChat_TakenAt(takes, "   ", posted, posted.AddSeconds(30)));
    }

    static DateTimeOffset? ClaudeChat_TakenAt(IReadOnlyList<CommentTake> takes, string words, DateTimeOffset posted, DateTimeOffset marked) =>
        CommentTake.TakenAt(takes, words, posted, marked).TryGetValue(out var at) ? at : null;
}
