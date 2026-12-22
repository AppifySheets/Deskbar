using System.Text;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Remote sessions step 6: a hosted session's transcript copied to the client by appended bytes (TranscriptMirror). The server's
// folder and the client's mirror are two temporary folders; the round trip is what HostedTranscripts and RemoteHosting.Share
// do with the link in between.
public sealed class TranscriptMirrorTests : IDisposable
{
    const string Session = "0a1b2c3d-1111-2222-3333-444455556666";
    const string Project = "C--work-Deskbar";
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-mirror-test-" + Guid.NewGuid().ToString("N"));
    readonly Guid task = Guid.NewGuid();

    string Server => Path.Combine(temp, "server", "projects");
    string Mirror => Path.Combine(temp, "client", "projects");
    string Main => Path.Combine(Server, Project, Session + ".jsonl");
    string Subagent(string name) => Path.Combine(Server, Project, Session, "subagents", name);

    public void Dispose()
    {
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
    }

    static void Append(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, text);
    }

    // One ask and its answer applied, as the client does it; the answer is returned for its More.
    TranscriptParts Sync(int budget = TranscriptMirror.Budget)
    {
        var want = new TranscriptWant(Guid.NewGuid(), task, Session, [.. TranscriptMirror.HaveIn(Mirror, Session)]) { Workflows = true, ModelCalls = true };
        var answer = TranscriptMirror.Read(want, Main, budget);
        Assert.Null(answer.Error);
        answer.Parts.ToList().ForEach(part => Assert.True(TranscriptMirror.Apply(Mirror, Session, part).IsSuccess));
        return answer;
    }

    string Mirrored(params string[] parts) => File.ReadAllText(Path.Combine([Mirror, .. parts]));

    [Fact]
    public void The_main_transcript_and_its_subagents_arrive_and_then_only_what_was_appended()
    {
        Append(Main, "{\"a\":1}\n");
        Append(Subagent("agent-x.jsonl"), "{\"s\":1}\n");

        Assert.False(Sync().More);
        Assert.Equal("{\"a\":1}\n", Mirrored(Project, Session + ".jsonl"));
        Assert.Equal("{\"s\":1}\n", Mirrored(Project, Session, "subagents", "agent-x.jsonl"));

        Append(Main, "{\"a\":2}\n");
        var second = Sync();
        // Only the new line crossed, from where the mirror ended.
        var part = Assert.Single(second.Parts);
        Assert.Equal(8, part.Offset);
        Assert.Equal("{\"a\":2}\n", Encoding.UTF8.GetString(TranscriptMirror.Decode(part.Data)));
        Assert.Equal("{\"a\":1}\n{\"a\":2}\n", Mirrored(Project, Session + ".jsonl"));

        // Nothing new: an empty answer, not More.
        var third = Sync();
        Assert.Empty(third.Parts);
        Assert.False(third.More);
    }

    // Deskbar task fa05e53b: a Workflow's agents write two folders deeper than a subagent does.
    [Fact]
    public void A_workflow_runs_agents_arrive_and_then_only_what_was_appended()
    {
        Append(Main, "{\"a\":1}\n");
        Append(Subagent(Path.Combine("workflows", "wf_1", "agent-w.jsonl")), "{\"w\":1}\n");

        Sync();
        Assert.Equal("{\"w\":1}\n", Mirrored(Project, Session, "subagents", "workflows", "wf_1", "agent-w.jsonl"));

        Append(Subagent(Path.Combine("workflows", "wf_1", "agent-w.jsonl")), "{\"w\":2}\n");
        Assert.Equal(8, Assert.Single(Sync().Parts).Offset);
        Assert.Equal("{\"w\":1}\n{\"w\":2}\n", Mirrored(Project, Session, "subagents", "workflows", "wf_1", "agent-w.jsonl"));
        Assert.Empty(Sync().Parts);
    }

    // Deskbar task ee8fa37d: the record of the compactions' calls comes along, but not to a client that does not say it takes it.
    [Fact]
    public void The_record_of_compactions_arrives_only_where_it_is_taken()
    {
        Append(Main, "{\"a\":1}\n");
        Append(Subagent(Path.Combine("model-calls", "calls.jsonl.record")), "{\"c\":1}\n");

        var between = new TranscriptWant(Guid.NewGuid(), task, Session, []) { Workflows = true };
        Assert.Equal([$"{Project}/{Session}.jsonl"], TranscriptMirror.Read(between, Main).Parts.Select(p => p.File));

        Sync();
        Assert.Equal("{\"c\":1}\n", Mirrored(Project, Session, "subagents", "model-calls", "calls.jsonl.record"));
        Assert.Empty(Sync().Parts);
        Assert.False(TranscriptMirror.IsSafe($"{Project}/{Session}/subagents/calls.jsonl.record", Session));
        Assert.False(TranscriptMirror.IsSafe($"{Project}/{Session}/subagents/model-calls/run.exe", Session));
    }

    // An older client refuses a Workflow agent's name, and one refused name holds off the session's whole mirror, so it is
    // sent only to a client that says it takes them.
    [Fact]
    public void An_older_client_is_not_sent_workflow_agents()
    {
        Append(Main, "{\"a\":1}\n");
        Append(Subagent("agent-x.jsonl"), "{\"s\":1}\n");
        Append(Subagent(Path.Combine("workflows", "wf_1", "agent-w.jsonl")), "{\"w\":1}\n");
        var older = (TranscriptWant)LinkJson.Read(LinkJson.Write(new TranscriptWant(Guid.NewGuid(), task, Session, [])).Replace(",\"workflows\":false", "")).Value;

        Assert.Equal([$"{Project}/{Session}.jsonl", $"{Project}/{Session}/subagents/agent-x.jsonl"],
            TranscriptMirror.Read(older, Main).Parts.Select(p => p.File));
    }

    [Fact]
    public void A_long_transcript_catches_up_over_several_answers_within_the_budget()
    {
        var text = string.Concat(Enumerable.Range(0, 100).Select(i => $"{{\"line\":{i}}}\n"));
        Append(Main, text);

        var rounds = 0;
        while (Sync(budget: 100).More) rounds++;

        Assert.True(rounds > 5);
        Assert.Equal(text, Mirrored(Project, Session + ".jsonl"));
    }

    [Fact]
    public void A_file_shorter_on_the_server_than_the_mirror_starts_again()
    {
        Append(Main, "{\"old\":true,\"long\":\"line\"}\n");
        Sync();
        File.WriteAllText(Main, "{\"new\":1}\n");

        Sync();

        Assert.Equal("{\"new\":1}\n", Mirrored(Project, Session + ".jsonl"));
    }

    [Fact]
    public void A_late_part_that_would_leave_a_gap_is_skipped()
    {
        Append(Main, "{\"a\":1}\n");
        Sync();

        var gap = new TranscriptPart($"{Project}/{Session}.jsonl", 100, Convert.ToBase64String("x"u8.ToArray()));
        var applied = TranscriptMirror.Apply(Mirror, Session, gap);

        Assert.True(applied.IsSuccess);
        Assert.True(applied.Value.HasNoValue);
        Assert.Equal("{\"a\":1}\n", Mirrored(Project, Session + ".jsonl"));
    }

    [Fact]
    public void The_mirror_finds_the_main_transcript_by_session()
    {
        Assert.True(TranscriptMirror.MainIn(Mirror, Session).HasNoValue);
        Append(Main, "{}\n");
        Sync();

        Assert.Equal(Path.Combine(Mirror, Project, Session + ".jsonl"), TranscriptMirror.MainIn(Mirror, Session).Value);
    }

    [Theory]
    [InlineData(Project + "/" + Session + ".jsonl", true)]
    [InlineData(Project + "/" + Session + "/subagents/agent-1.jsonl", true)]
    [InlineData(Project + "/" + Session + "/subagents/workflows/wf_1/agent-1.jsonl", true)]
    [InlineData(Project + "/" + Session + "/subagents/workflows/../agent-1.jsonl", false)]
    [InlineData(Project + "/" + Session + "/subagents/workflows/wf_1/agent-1.txt", false)]
    [InlineData(Project + "/" + Session + "/subagents/other/wf_1/agent-1.jsonl", false)]
    [InlineData(Project + "/" + Session + "/subagents/workflows/wf_1/deeper/agent-1.jsonl", false)]
    [InlineData("../" + Session + ".jsonl", false)]
    [InlineData(Project + "/../" + Session + ".jsonl", false)]
    [InlineData("C:/" + Session + ".jsonl", false)]
    [InlineData(Project + "\\x/" + Session + ".jsonl", false)]
    [InlineData(Project + "/other-session.jsonl", false)]
    [InlineData(Project + "/" + Session + "/subagents/agent-1.txt", false)]
    [InlineData(Project + "/" + Session + "/other/agent-1.jsonl", false)]
    [InlineData(Project + "/" + Session + "/subagents/../x.jsonl", false)]
    [InlineData(Session + ".jsonl", false)]
    [InlineData("", false)]
    public void Only_the_asked_sessions_own_files_may_be_written(string file, bool safe) =>
        Assert.Equal(safe, TranscriptMirror.IsSafe(file, Session));

    [Fact]
    public void An_answer_has_no_character_the_links_json_would_escape()
    {
        // Every byte value, so base64 would have both "+" and "/" (review of step 6, finding 1).
        var all = Enumerable.Range(0, 256).Select(b => (byte)b).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(Main)!);
        File.WriteAllBytes(Main, [.. all, .. all, .. all]);

        var answer = TranscriptMirror.Read(new TranscriptWant(Guid.NewGuid(), task, Session, []), Main);
        var data = Assert.Single(answer.Parts).Data;

        Assert.DoesNotContain('+', data);
        Assert.DoesNotContain('/', data);
        Assert.DoesNotContain("\\u", LinkJson.Write(answer));
        Sync();
        Assert.Equal([.. all, .. all, .. all], File.ReadAllBytes(Path.Combine(Mirror, Project, Session + ".jsonl")));
    }

    [Theory]
    [InlineData("COM1.jsonl")]
    [InlineData("nul.jsonl")]
    [InlineData("LPT9.x.jsonl")]
    public void A_device_name_is_refused(string name) =>
        Assert.False(TranscriptMirror.IsSafe($"{Project}/{Session}/subagents/{name}", Session));

    [Fact]
    public void A_refused_name_writes_nothing()
    {
        var evil = new TranscriptPart("../../evil.jsonl", 0, Convert.ToBase64String("x"u8.ToArray()));

        Assert.True(TranscriptMirror.Apply(Mirror, Session, evil).IsFailure);
        Assert.False(Directory.Exists(temp));
    }

    [Fact]
    public void The_messages_cross_the_wire()
    {
        var ask = Guid.NewGuid();
        LinkMessage want = new TranscriptWant(ask, task, Session, [new TranscriptHave($"{Project}/{Session}.jsonl", 42)]);
        LinkMessage parts = new TranscriptParts(ask, task, Session, [new TranscriptPart($"{Project}/{Session}.jsonl", 42, "eA==")], true, null);
        LinkMessage refused = new TranscriptParts(ask, task, Session, [], false, "no record");

        Assert.Equal(want, LinkJson.Read(LinkJson.Write(want)).Value);
        Assert.Equal(parts, LinkJson.Read(LinkJson.Write(parts)).Value);
        Assert.Equal(refused, LinkJson.Read(LinkJson.Write(refused)).Value);
    }
}
