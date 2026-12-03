using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The one stream of a task's comments and its session's transcript (ClaudeChatStream), and which session's transcript a
// page follows (ClaudeChatSource). Every line is made up. The "resume" road is built from SessionBriefing's OWN text, since
// no real transcript of a resumed comment exists on this machine (see the header of ClaudeChatStream).
public class ClaudeChatStreamTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-02T03:00:00Z");

    static string J(string text) => JsonSerializer.Serialize(text);
    static string Stamp(int seconds) => T0.AddSeconds(seconds).ToString("o");

    static string Human(string text, int at) =>
        $$$"""{"type":"user","uuid":{{{J("u-" + at)}}},"timestamp":"{{{Stamp(at)}}}","origin":{"kind":"human"},"message":{"role":"user","content":{{{J(text)}}}}}""";

    static string Said(string text, int at) =>
        $$$"""{"type":"assistant","uuid":{{{J("a-" + at)}}},"timestamp":"{{{Stamp(at)}}}","message":{"id":{{{J("m-" + at)}}},"model":"claude-test","content":[{"type":"text","text":{{{J(text)}}}}]}}""";

    static string Tool(string id, string name, string input, int at) =>
        $$$"""{"type":"assistant","uuid":"a-{{{id}}}","timestamp":"{{{Stamp(at)}}}","message":{"id":"m-{{{id}}}","model":"claude-test","content":[{"type":"tool_use","id":{{{J(id)}}},"name":{{{J(name)}}},"input":{{{input}}}}]}}""";

    static string Shell(string id, string command, int at) => Tool(id, "Bash", JsonSerializer.Serialize(new { command }), at);

    static TaskItem Task() => new(Guid.NewGuid(), "sample task", Guid.NewGuid(), Deskbar.Core.Tasks.TaskStatus.InProgress, "", Maybe<string>.None, T0, T0, T0, [], []);

    static IReadOnlyList<ChatItem> Chat(params string[] lines) => ClaudeChat.Parse(lines);

    static string[] Texts(StreamView view) =>
        [.. view.Entries.Select(e => e.Item switch { null => "comment:" + e.Key, ChatMessage m => m.Text, ChatSteps s => "steps:" + s.Steps.Count, ChatMarker m => "marker", _ => "?" })];

    // ---- the merge --------------------------------------------------------------------------------------------------

    [Fact]
    public void Items_and_comments_are_ordered_by_time()
    {
        var view = ClaudeChatStream.Build(Chat(Human("one", 0), Said("three", 20), Said("five", 40)),
            [new("c2", T0.AddSeconds(10)), new("c4", T0.AddSeconds(30))], earlierCommentsFolded: false);

        Assert.Equal(["one", "comment:c2", "three", "comment:c4", "five"], Texts(view));
        Assert.Equal(0, view.Earlier);
    }

    // ---- keep-warm rounds fold into one line (task 86b48f4a) ---------------------------------------------------------

    static string Round(int at) => Human(SessionBriefing.KeepWarm(Guid.Parse("2c3b4c5c-0000-0000-0000-000000000000")), at);

    [Fact]
    public void Rounds_in_a_row_are_one_line_keyed_by_the_last_and_counting_them_all()
    {
        var view = ClaudeChatStream.Build(Chat(Said("waiting on you", 0), Round(3000), Said("OK", 3001), Round(6000), Said("OK", 6001), Round(9000), Said("OK", 9001)),
            [], earlierCommentsFolded: false);

        Assert.Equal(["waiting on you", "marker"], Texts(view));
        var line = view.Entries[^1];
        var marker = Assert.IsType<ChatMarker>(line.Item);
        Assert.Equal("u-9000", line.Key);
        Assert.Equal(3, marker.Rounds);
        Assert.Equal(T0.AddSeconds(3000), marker.Since.Value);
        Assert.Equal(T0.AddSeconds(9000), line.At);
    }

    [Fact]
    public void A_comment_between_rounds_keeps_them_apart()
    {
        var view = ClaudeChatStream.Build(Chat(Round(3000), Said("OK", 3001), Round(6000), Said("OK", 6001)),
            [new("c1", T0.AddSeconds(4000))], earlierCommentsFolded: false);

        Assert.Equal(["marker", "comment:c1", "marker"], Texts(view));
        Assert.All(view.Entries.Select(e => e.Item).OfType<ChatMarker>(), m => Assert.Equal(1, m.Rounds));
    }

    [Fact]
    public void A_comment_wins_a_tie_and_one_after_the_last_item_goes_last()
    {
        var view = ClaudeChatStream.Build(Chat(Human("one", 0), Said("two", 10)),
            [new("tie", T0.AddSeconds(10)), new("late", T0.AddSeconds(99))], earlierCommentsFolded: false);

        Assert.Equal(["one", "comment:tie", "two", "comment:late"], Texts(view));
    }

    [Fact]
    public void An_item_without_a_time_follows_its_predecessor()
    {
        const string noTime = """{"type":"assistant","uuid":"nt","message":{"id":"m","model":"claude-test","content":[{"type":"text","text":"untimed"}]}}""";
        var view = ClaudeChatStream.Build(Chat(Human("one", 10), noTime, Said("later", 50)),
            [new("c", T0.AddSeconds(20))], earlierCommentsFolded: false);

        Assert.Equal(["one", "untimed", "comment:c", "later"], Texts(view));
    }

    // THE CAP IS ON THE SESSION'S ITEMS ALONE: a comment is never counted and never cut (tester M2).
    [Fact]
    public void The_stream_keeps_only_the_last_items_and_counts_the_rest()
    {
        var lines = Enumerable.Range(0, 10).Select(i => Said($"m{i}", i * 10)).ToArray();

        var view = ClaudeChatStream.Build(Chat(lines), [new("c", T0.AddSeconds(95))], earlierCommentsFolded: false, maxDrawn: 4);

        Assert.Equal(["m6", "m7", "m8", "m9", "comment:c"], Texts(view));
        Assert.Equal(6, view.Earlier);
    }

    [Fact]
    public void A_comment_on_the_cut_side_stays_in_the_stream()
    {
        var lines = Enumerable.Range(0, 10).Select(i => Said($"m{i}", i * 10)).ToArray();
        var comments = new StreamComment[] { new("old", T0.AddSeconds(15)), new("older", T0.AddSeconds(-5)), new("middle", T0.AddSeconds(35)) };

        var view = ClaudeChatStream.Build(Chat(lines), comments, earlierCommentsFolded: false, maxDrawn: 4);

        // Every comment is there, before the first kept item, in its order by time; the items before them are the "earlier".
        Assert.Equal(["comment:older", "comment:old", "comment:middle", "m6", "m7", "m8", "m9"], Texts(view));
        Assert.Equal(6, view.Earlier);
        Assert.Equal(comments.Length, view.Entries.Count(e => e.IsComment));
    }

    [Fact]
    public void Asking_for_more_items_brings_the_earlier_ones_back_in_their_place()
    {
        var lines = Enumerable.Range(0, 10).Select(i => Said($"m{i}", i * 10)).ToArray();
        var comments = new StreamComment[] { new("c", T0.AddSeconds(15)) };

        var more = ClaudeChatStream.Build(Chat(lines), comments, earlierCommentsFolded: false, maxDrawn: 4 + 4);

        Assert.Equal(["m2", "m3", "m4", "m5", "m6", "m7", "m8", "m9"], Texts(more).Where(t => !t.StartsWith("comment:")));
        Assert.Equal(2, more.Earlier);
        Assert.Equal("comment:c", Texts(ClaudeChatStream.Build(Chat(lines), comments, false, maxDrawn: 10))[2]);
    }
    // The thread folds all but its latest comments; the history before the oldest shown one folds with them.
    [Fact]
    public void Items_older_than_the_oldest_shown_comment_fold_with_the_earlier_comments()
    {
        var chat = Chat(Said("old", 0), Said("older still", 5), Said("new", 100));
        var comments = new StreamComment[] { new("c", T0.AddSeconds(50)) };

        Assert.Equal(["comment:c", "new"], Texts(ClaudeChatStream.Build(chat, comments, earlierCommentsFolded: true)));
        Assert.Equal(["old", "older still", "comment:c", "new"], Texts(ClaudeChatStream.Build(chat, comments, earlierCommentsFolded: false)));
    }

    // ---- nothing twice ----------------------------------------------------------------------------------------------

    [Fact]
    public void A_comment_delivered_by_a_resume_is_not_shown_twice()
    {
        // The prompt Deskbar hands a resumed session, from the app's own text.
        var resumed = SessionBriefing.Commented(Task(), "please check the footer");
        var chat = Chat(Human("Join in", 0), Human(resumed, 10), Said("on it", 20));

        var view = ClaudeChatStream.Build(chat, [new("c", T0.AddSeconds(9))], earlierCommentsFolded: false);

        Assert.Equal(["Join in", "comment:c", "on it"], Texts(view));
        Assert.DoesNotContain(view.Entries, e => e.Item is ChatMessage m && m.Text.Contains("please check the footer"));
    }

    [Fact]
    public void The_managers_comment_a_reevaluate_request_a_stalled_ask_and_the_keepers_message_are_dropped()
    {
        var task = Task();
        var fromDeskbar = new[]
        {
            SessionBriefing.Commented(task, "from the manager", byManager: true),
            SessionBriefing.Reevaluate(task),
            SessionBriefing.StalledNudge(task),
            SessionKeeper.ContinueMessage,
        };

        var view = ClaudeChatStream.Build(Chat(fromDeskbar.Select((text, i) => Human(text, i)).Append(Said("done", 99)).ToArray()), [], false);

        Assert.Equal(["done"], Texts(view));
    }

    [Fact]
    public void The_first_message_of_a_session_is_dropped()
    {
        var first = ClaudeStart.FirstMessage(Task());

        var view = ClaudeChatStream.Build(Chat(Human(first, 0), Said("joined", 5)), [], false);

        Assert.Equal(["joined"], Texts(view));
    }

    [Fact]
    public void A_prompt_the_owner_types_in_the_terminal_stays()
    {
        var view = ClaudeChatStream.Build(Chat(Human("please also run the build", 0), Said("ok", 5)), [], false);

        Assert.Equal(["please also run the build", "ok"], Texts(view));
    }

    // The measured road: a running session's waiter hands the comment over as a task-notification user line. ClaudeChat
    // never shows such a line, so the board's comment is the only copy.
    [Fact]
    public void A_comment_delivered_by_the_waiter_is_not_in_the_chat()
    {
        var text = "<task-notification>\n<summary>Stop hook feedback</summary>\n</task-notification>\n<system-reminder>\nStop hook blocking error from command \"Stop\": "
            + SessionBriefing.Commented(Task(), "a comment") + "</system-reminder>";
        var line = $$$"""{"type":"user","uuid":"w1","timestamp":"{{{Stamp(5)}}}","origin":{"kind":"task-notification","producer":"session-task"},"promptSource":"system","message":{"role":"user","content":{{{J(text)}}}}}""";

        var view = ClaudeChatStream.Build(Chat(Said("working", 0), line, Said("saw it", 9)), [new("c", T0.AddSeconds(4))], false);

        Assert.Equal(["working", "comment:c", "saw it"], Texts(view));
    }

    // ---- housekeeping -----------------------------------------------------------------------------------------------

    [Fact]
    public void Deskbars_own_shim_calls_leave_a_run_and_a_run_of_only_those_is_not_drawn()
    {
        var chat = Chat(
            Said("starting", 0),
            Shell("h1", "deskbar.cmd task status-line 'working' --session s1", 1),
            Shell("h2", "\"$APPDATA/Deskbar/deskbar.cmd\" task comment - --session s1", 2),
            Said("midway", 10),
            Shell("h3", "deskbar.cmd task join abc --session s1", 11),
            Shell("r1", "dotnet test", 12),
            Tool("r2", "Read", """{"file_path":"/x/Sample.cs"}""", 13));

        var view = ClaudeChatStream.Build(chat, [], false);

        Assert.Equal(["starting", "midway", "steps:2"], Texts(view));
        var run = Assert.IsType<ChatSteps>(view.Entries[^1].Item);
        Assert.Equal("h3", run.Id);
        Assert.Equal(["dotnet test", "Sample.cs"], run.Steps.Select(s => s.Label));
    }

    [Fact]
    public void Visible_leaves_the_chat_alone_when_there_is_nothing_to_drop()
    {
        var chat = Chat(Human("hi", 0), Said("yo", 1), Shell("r", "git status", 2));

        Assert.Equal(chat.Count, ClaudeChatStream.Visible(chat).Count);
    }

    // ---- a closing reply after a question folds (task 17facd3c) ----------------------------------------------------

    static bool[] AfterAsk(StreamView view) =>
        [.. view.Entries.Select(e => e.Item).OfType<ChatMessage>().Select(m => m.AfterAsk)];

    [Fact]
    public void Claudes_reply_after_a_task_ask_in_the_same_turn_is_marked()
    {
        var chat = Chat(
            Human("why can't i close?", 0),
            Said("checking", 1),
            Shell("r1", "git log", 2),
            Shell("a1", "\"$APPDATA/Deskbar/deskbar.cmd\" task ask - --session s1 <<'EOF'", 3),
            Said("Pick one: detach it, or close it yourself.", 4));

        var view = ClaudeChatStream.Build(chat, [], false);

        Assert.Equal(["why can't i close?", "checking", "steps:1", "Pick one: detach it, or close it yourself."], Texts(view));
        Assert.Equal([false, false, true], AfterAsk(view));
    }

    [Fact]
    public void The_owners_next_prompt_ends_the_turn_and_its_replies_are_not_marked()
    {
        var chat = Chat(
            Shell("a1", "deskbar.cmd task ask - --session s1", 0),
            Said("asked", 1),
            Human("detach", 10),
            Said("done", 11));

        Assert.Equal([true, false, false], AfterAsk(ClaudeChatStream.Build(chat, [], false)));
    }

    [Fact]
    public void A_comment_delivered_by_a_resume_ends_the_turn_though_it_is_not_drawn()
    {
        var chat = Chat(
            Shell("a1", "deskbar.cmd task ask - --session s1", 0),
            Said("asked", 1),
            Human(SessionBriefing.Commented(Task(), "detach"), 10),
            Said("detached", 11));

        var view = ClaudeChatStream.Build(chat, [], false);

        Assert.Equal(["asked", "detached"], Texts(view));
        Assert.Equal([true, false], AfterAsk(view));
    }

    // A waiter's wake (the owner's comment handed over by the Stop hook) or a background job's report is a task-notification:
    // it starts a new turn but leaves no item in the chat, so the turn boundary has to come from the reader (review finding 1).
    [Fact]
    public void A_task_notification_wake_ends_the_turn_though_it_leaves_no_item()
    {
        var wake = $$$"""{"type":"user","uuid":"w1","timestamp":"{{{Stamp(10)}}}","origin":{"kind":"task-notification"},"message":{"role":"user","content":{{{J("<task-notification>\n<summary>Deskbar</summary>\n</task-notification>")}}}}}""";
        var chat = Chat(
            Shell("a1", "deskbar.cmd task ask - --session s1", 0),
            Said("asked", 1),
            wake,
            Said("the real answer", 11));

        Assert.Equal([true, false], AfterAsk(ClaudeChatStream.Build(chat, [], false)));
    }

    // The forms Claude really writes (review finding 2, measured over 1055 ask commands on this machine): the shim in a
    // variable, a PowerShell here-string first, the result piped on, the ask chained after another command.
    [Theory]
    [InlineData("D=\"$APPDATA/Deskbar/deskbar.cmd\"; S=s1; \"$D\" task status-line - --session $S <<'EOF'\nworking\nEOF\n\"$D\" task ask - --session $S <<'EOF'\nPick one\nEOF")]
    [InlineData("@'\nPick one: A or B\n'@ | & \"$env:APPDATA\\Deskbar\\deskbar.cmd\" task ask - --session s1")]
    [InlineData("\"$APPDATA/Deskbar/deskbar.cmd\" task ask - --session s1 <<'EOF' | head -3\nPick one\nEOF")]
    [InlineData("git push -q && deskbar task ask - --deploy --session s1 <<'EOF'\nRedeploy it\nEOF")]
    [InlineData("$d = \"$env:APPDATA\\Deskbar\\deskbar.cmd\"; & $d task ask - --session s1")]
    public void Each_real_form_of_an_ask_marks_the_reply(string command)
    {
        var chat = Chat(Shell("a1", command, 0), Said("asked", 1));

        Assert.Equal([true], AfterAsk(ClaudeChatStream.Build(chat, [], false)));
    }

    [Fact]
    public void A_question_body_that_mentions_task_ask_is_data_not_an_ask()
    {
        var chat = Chat(Shell("c1", "deskbar.cmd task comment - --session s1 <<'EOF'\nI will run deskbar.cmd task ask later\nEOF", 0), Said("noted", 1));

        Assert.Equal([false], AfterAsk(ClaudeChatStream.Build(chat, [], false)));
    }

    [Fact]
    public void Other_shim_calls_and_a_command_that_only_mentions_ask_mark_nothing()
    {
        var chat = Chat(
            Shell("h1", "deskbar.cmd task status-line - --session s1", 0),
            Shell("g1", "grep -n \"task ask\" README.md", 1),
            Said("done", 2));

        Assert.Equal([false], AfterAsk(ClaudeChatStream.Build(chat, [], false)));
    }

    static TaskSession Session(string id, int joinedSeconds, bool ended = false, bool replaced = false) =>
        new(id, @"C:\made\up", T0.AddSeconds(joinedSeconds), ended ? T0.AddSeconds(joinedSeconds + 1) : Maybe<DateTimeOffset>.None)
        {
            ReplacedAt = replaced ? T0 : Maybe<DateTimeOffset>.None,
        };

    static ChatSource Choose(TaskSession[] sessions, IReadOnlyDictionary<string, SessionState> states, params string[] withTranscript) =>
        ClaudeChatSource.Choose(sessions, s => states[s.Id], s => withTranscript.Contains(s.Id) ? "C:\\t\\" + s.Id + ".jsonl" : Maybe<string>.None);

    // Of two live sessions the page follows the one that last wrote on the thread, the one a comment reaches (SessionRank,
    // Deskbar task 34de1617), not the newer one that joined without a word.
    [Fact]
    public void Of_two_live_sessions_the_page_follows_the_one_that_last_wrote()
    {
        var states = new Dictionary<string, SessionState> { ["asker"] = SessionState.Idle, ["newcomer"] = SessionState.Idle };
        var source = ClaudeChatSource.Choose([Session("asker", 0), Session("newcomer", 100)], s => states[s.Id],
            s => "C:\\t\\" + s.Id + ".jsonl", [new TaskComment(Guid.NewGuid(), "asker", T0.AddSeconds(50), "a question")]);

        Assert.Equal("asker", source.SessionId);
    }

    [Fact]
    public void A_live_session_comes_before_a_newer_ended_one()
    {
        var source = Choose([Session("old-live", 0), Session("new-ended", 100, ended: true)],
            new Dictionary<string, SessionState> { ["old-live"] = SessionState.Idle, ["new-ended"] = SessionState.Ended }, "old-live", "new-ended");

        Assert.Equal(new ChatSource(ChatSourceKind.Live, "C:\\t\\old-live.jsonl", "old-live"), source);
    }

    [Fact]
    public void Of_ended_sessions_the_newest_with_a_transcript_comes_first()
    {
        var source = Choose([Session("a", 0, true), Session("b", 50, true), Session("c", 100, true)],
            new Dictionary<string, SessionState> { ["a"] = SessionState.Ended, ["b"] = SessionState.Ended, ["c"] = SessionState.Expired }, "a", "b");

        Assert.Equal(new ChatSource(ChatSourceKind.Ended, "C:\\t\\b.jsonl", "b"), source);
    }

    [Fact]
    public void A_session_that_clear_replaced_is_skipped()
    {
        var source = Choose([Session("replaced", 100, replaced: true), Session("current", 0)],
            new Dictionary<string, SessionState> { ["replaced"] = SessionState.Idle, ["current"] = SessionState.Idle }, "replaced", "current");

        Assert.Equal("current", source.SessionId);
    }

    [Fact]
    public void No_session_means_nothing_to_read() =>
        Assert.Equal(ChatSource.Nothing, Choose([], new Dictionary<string, SessionState>()));

    [Fact]
    public void Only_replaced_sessions_mean_nothing_to_read() =>
        Assert.Equal(ChatSourceKind.None, Choose([Session("r", 0, replaced: true)], new Dictionary<string, SessionState> { ["r"] = SessionState.Idle }, "r").Kind);

    [Fact]
    public void Sessions_whose_transcripts_are_gone_are_expired()
    {
        var source = Choose([Session("a", 0, true), Session("b", 10, true)],
            new Dictionary<string, SessionState> { ["a"] = SessionState.Expired, ["b"] = SessionState.Expired });

        Assert.Equal(new ChatSource(ChatSourceKind.Expired, null, null), source);
    }

    // A session that has just started has no file yet; it is looked at again, never called expired.
    [Fact]
    public void A_running_session_without_its_file_yet_is_live_with_no_path()
    {
        var source = Choose([Session("fresh", 0), Session("old", -100, true)],
            new Dictionary<string, SessionState> { ["fresh"] = SessionState.Working, ["old"] = SessionState.Ended }, "old");

        Assert.Equal(new ChatSource(ChatSourceKind.Live, null, "fresh"), source);
    }
}
