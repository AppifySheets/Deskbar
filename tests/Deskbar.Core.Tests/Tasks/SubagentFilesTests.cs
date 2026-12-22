using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task fa05e53b (reports #180 and #182): the calls of a session's helper agents, a Workflow run's included, are the
// session's spend. A temporary projects folder with one session, laid out as Claude Code writes it.
public sealed class SubagentFilesTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
    readonly string projects = Directory.CreateTempSubdirectory("deskbar-subagents-").FullName;

    string Main => Path.Combine(projects, "P", "s1.jsonl");
    string Subagent => Path.Combine(projects, "P", "s1", "subagents", "agent-a.jsonl");
    string Workflow => Path.Combine(projects, "P", "s1", "subagents", "workflows", "wf_1", "agent-b.jsonl");

    string Record => Path.Combine(projects, "P", "s1", "subagents", "model-calls", "calls.jsonl.record");

    public void Dispose() => Directory.Delete(projects, recursive: true);

    static string Line(string id) =>
        "{\"type\":\"assistant\",\"timestamp\":\"" + T0.UtcDateTime.ToString("O") + "\",\"requestId\":\"r" + id
        + "\",\"message\":{\"id\":\"m" + id + "\",\"model\":\"claude-opus-5-5\",\"usage\":{\"input_tokens\":1,"
        + "\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":0,\"output_tokens\":1}}}\n";

    void Written()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Workflow)!);
        File.WriteAllText(Main, Line("main"));
        File.WriteAllText(Subagent, Line("sub"));
        File.WriteAllText(Workflow, Line("flow"));
    }

    [Fact]
    public void The_reader_counts_a_workflows_agents_as_the_sessions()
    {
        Written();
        var reader = new UsageReader();

        Assert.Equal(["mflow|rflow", "mmain|rmain", "msub|rsub"], reader.CallsOf(Main).Select(c => c.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["mmain|rmain"], reader.OwnCallsOf(Main).Select(c => c.Key));
        // A helper's big write is not a context of the session's gone cold (UsageReader.RewritesOf).
        Assert.Equal(["mflow|rflow", "msub|rsub"], reader.RewritesOf(Main).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_file_belongs_to_its_session()
    {
        Assert.Equal(("s1", "P", false), SubagentFiles.OwnerOf(projects, Main).Value);
        Assert.Equal(("s1", "P", true), SubagentFiles.OwnerOf(projects, Subagent).Value);
        Assert.Equal(("s1", "P", true), SubagentFiles.OwnerOf(projects, Workflow).Value);
        Assert.True(SubagentFiles.OwnerOf(projects, Path.Combine(projects, "loose.jsonl")).HasNoValue);
        Assert.True(SubagentFiles.OwnerOf(projects, Path.Combine(projects, "P", "s1", "other", "x.jsonl")).HasNoValue);
    }

    // Deskbar task b67fb992: a job's sign of life is its own files', and a Workflow run's is the newest of its agents'.
    [Fact]
    public void A_jobs_last_write_is_its_own_files_newest()
    {
        Written();
        var (sub, flow) = (T0.AddMinutes(1), T0.AddMinutes(5));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Workflow)!, "journal.jsonl"), "");
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(Workflow)!, "journal.jsonl"), T0.UtcDateTime);
        File.SetLastWriteTimeUtc(Subagent, sub.UtcDateTime);
        File.SetLastWriteTimeUtc(Workflow, flow.UtcDateTime);
        // A compaction's record is spend, not a helper at work: it is no write here.
        var record = Path.Combine(projects, "P", "s1", SubagentFiles.Folder, SubagentFiles.ModelCalls, "calls" + SubagentFiles.RecordExtension);
        Directory.CreateDirectory(Path.GetDirectoryName(record)!);
        File.WriteAllText(record, "");
        Assert.Contains(record, SubagentFiles.Of(Main));
        BackgroundJob Job(string id, BackgroundKind kind, string run = "") => new(id, kind, "label", T0) { Run = run };

        Assert.Equal([T0, sub, flow], SubagentFiles.WritesOf(Main).Order());
        Assert.Equal(sub, SubagentFiles.LastWriteOf(Main, Job("a", BackgroundKind.Agent)).Value);
        Assert.Equal(flow, SubagentFiles.LastWriteOf(Main, Job("w1", BackgroundKind.Workflow, "wf_1")).Value);
        Assert.True(SubagentFiles.LastWriteOf(Main, Job("w2", BackgroundKind.Workflow, "wf_2")).HasNoValue);
        Assert.True(SubagentFiles.LastWriteOf(Main, Job("w3", BackgroundKind.Workflow)).HasNoValue);
        Assert.True(SubagentFiles.LastWriteOf(Main, Job("a", BackgroundKind.Command)).HasNoValue);
    }

    // The five-hour window can reset while the session waits on a Workflow: its own file is older than the window then.
    [Fact]
    public void A_session_whose_helpers_alone_wrote_since_still_wrote()
    {
        Written();
        var after = T0.UtcDateTime;
        File.SetLastWriteTimeUtc(Main, after.AddMinutes(-20));
        File.SetLastWriteTimeUtc(Subagent, after.AddMinutes(-30));
        File.SetLastWriteTimeUtc(Workflow, after.AddMinutes(-10));
        Assert.False(SubagentFiles.WrittenSince(new FileInfo(Main), after));

        File.SetLastWriteTimeUtc(Workflow, after.AddMinutes(5));
        Assert.True(SubagentFiles.WrittenSince(new FileInfo(Main), after));

        // A session silent for longer than QuietMain is not looked into.
        File.SetLastWriteTimeUtc(Main, after - SubagentFiles.QuietMain - TimeSpan.FromMinutes(1));
        Assert.False(SubagentFiles.WrittenSince(new FileInfo(Main), after));
    }

    // A helper's prompt is no turn of the session's, whether or not its line says isSidechain: after one, the helper's own
    // calls would read as typed by the user instead of the wake that started the work.
    [Fact]
    public void A_helpers_prompt_starts_no_turn_and_its_calls_stay()
    {
        var prompt = "{\"type\":\"user\",\"promptId\":\"p1\",\"timestamp\":\"" + T0.UtcDateTime.ToString("O") + "\",\"message\":{\"role\":\"user\",\"content\":\"go\"}}";
        Assert.Single(ClaudeTurns.StartsOf([prompt]));

        var kept = SubagentFiles.WithoutTurns([prompt, Line("flow")]).ToList();

        Assert.Empty(ClaudeTurns.StartsOf(kept));
        Assert.Equal(["mflow|rflow"], ClaudeUsage.CallsOf(kept).Select(c => c.Key));
    }

    // The three lines of one compaction's call (ClaudeUsage's header), shortened from a real record.
    static string Sent(string id, string model) =>
        "{\"parentUuid\":null,\"isSidechain\":true,\"agentId\":\"model-calls\",\"type\":\"attachment\",\"uuid\":\"" + id + "1\",\"timestamp\":\""
        + T0.UtcDateTime.ToString("O") + "\",\"attachment\":{\"type\":\"model_call\",\"source\":\"compact\",\"sent\":{\"model\":\"" + model + "\"}}}\n"
        + "{\"parentUuid\":\"" + id + "1\",\"isSidechain\":true,\"promptId\":\"p\",\"agentId\":\"model-calls\",\"type\":\"user\",\"message\":{\"role\":\"user\","
        + "\"content\":\"CRITICAL\"},\"isMeta\":true,\"uuid\":\"" + id + "2\",\"timestamp\":\"" + T0.UtcDateTime.ToString("O") + "\"}\n";

    static string Came(string id, string rest) =>
        "{\"parentUuid\":\"" + id + "2\",\"isSidechain\":true,\"agentId\":\"model-calls\",\"type\":\"attachment\",\"uuid\":\"" + id + "3\",\"timestamp\":\""
        + T0.AddMinutes(1).UtcDateTime.ToString("O") + "\",\"attachment\":{\"type\":\"model_call\",\"source\":\"compact\",\"came\":{\"requestId\":\"req_" + id + "\"," + rest + "}}}\n";

    const string Usage = "\"isAborted\":false,\"isAnswered\":true,\"usage\":{\"input_tokens\":19670,\"cache_creation_input_tokens\":319630,"
        + "\"cache_read_input_tokens\":7,\"output_tokens\":3398,\"cache_creation\":{\"ephemeral_1h_input_tokens\":0,\"ephemeral_5m_input_tokens\":319630},\"speed\":\"standard\"}";

    // Deskbar task ee8fa37d: the call a compaction makes, whose two halves can land in two reads.
    [Fact]
    public void The_reader_counts_a_compactions_own_call_once_it_came()
    {
        Written();
        Directory.CreateDirectory(Path.GetDirectoryName(Record)!);
        File.WriteAllText(Record, Sent("a", "claude-sonnet-5-5"));
        var reader = new UsageReader();
        Assert.Equal(3, reader.CallsOf(Main).Count);

        File.AppendAllText(Record, Came("a", Usage));
        var expected = new UsageCall("compact|req_a", T0.AddMinutes(1), "claude-sonnet-5-5", 19_670, 319_630, 0, 7, 3_398, false, Compaction: true);
        Assert.Equal(expected, Assert.Single(reader.CallsOf(Main), c => c.Compaction));
        // The session's own context holds none of it, and its write is no context gone cold.
        Assert.Equal(["mmain|rmain"], reader.OwnCallsOf(Main).Select(c => c.Key));
        Assert.Contains("compact|req_a", reader.RewritesOf(Main));

        // The next compaction's call is found beside the first.
        File.AppendAllText(Record, Sent("b", "claude-opus-5-5") + Came("b", Usage));
        Assert.Equal(["claude-sonnet-5-5", "claude-opus-5-5"], reader.CallsOf(Main).Where(c => c.Compaction).Select(c => c.Model));
        Assert.Equal(("s1", "P", true), SubagentFiles.OwnerOf(projects, Record).Value);
    }

    // Two calls open at once keep their own models; one refused (429) or aborted has no usage and is no call.
    [Fact]
    public void Each_compactions_call_has_its_own_model_and_a_failed_one_is_none()
    {
        var lines = (Sent("a", "claude-sonnet-5-5") + Sent("b", "claude-opus-5-5") + Came("a", Usage) + Came("b", Usage)
            + Sent("c", "claude-opus-5-5") + Came("c", "\"status\":429,\"isAborted\":false,\"isAnswered\":false")
            + Sent("d", "claude-opus-5-5") + Came("d", "\"isAborted\":true,\"isAnswered\":false")).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // As the digest reads them: the prompt's line starts no turn, and dropping turns keeps the chain whole.
        Assert.Equal([("compact|req_a", "claude-sonnet-5-5"), ("compact|req_b", "claude-opus-5-5")],
            ClaudeUsage.CallsOf(SubagentFiles.WithoutTurns(lines)).Select(c => (c.Key, c.Model)));
    }

    // Only the record in its own folder is read; another file with that ending is not a transcript.
    [Fact]
    public void Only_transcripts_and_the_record_hold_calls()
    {
        Assert.True(SubagentFiles.Holds(Main));
        Assert.True(SubagentFiles.Holds(Record));
        Assert.False(SubagentFiles.Holds(Main + ".record"));
        Assert.False(SubagentFiles.Holds(Main + ".bak"));
    }

    [Fact]
    public void A_session_with_no_helpers_lists_none() => Assert.Empty(SubagentFiles.Of(Main));
}
