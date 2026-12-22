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

    [Fact]
    public void A_session_with_no_helpers_lists_none() => Assert.Empty(SubagentFiles.Of(Main));
}
