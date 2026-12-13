using System.IO;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// HostedOutcome: why a hosted session ended, read from its background job's state.json (Deskbar task 16e20e78). The JSON
// here is shaped as Claude Code 2.1.346 writes the file (measured 2026-12-13 on this PC's ~/.claude/jobs).
public class HostedOutcomeTests
{
    [Fact]
    public void A_failed_job_says_what_made_it_fail()
    {
        var outcome = HostedOutcome.Parse("""{"state":"failed","detail":"stuck on a startup dialog","tempo":"idle","output":null}""");

        Assert.Equal("failed: stuck on a startup dialog", outcome.Value.Reason().Value);
    }

    [Fact]
    public void A_finished_job_gives_its_last_words_folded_to_one_line()
    {
        var outcome = HostedOutcome.Parse("""{"state":"done","detail":"checked the PR","output":{"result":"Nothing to do:\n\nthe PR   is already merged."}}""");

        Assert.Equal("Nothing to do: the PR is already merged.", outcome.Value.Reason().Value);
    }

    [Fact]
    public void A_finished_job_without_last_words_gives_its_last_line()
    {
        var outcome = HostedOutcome.Parse("""{"state":"done","detail":"exit 4","output":null}""");

        Assert.Equal("exit 4", outcome.Value.Reason().Value);
    }

    [Fact]
    public void A_stopped_job_says_it_was_stopped_once()
    {
        Assert.Equal("stopped", HostedOutcome.Parse("""{"state":"stopped","detail":"stopped"}""").Value.Reason().Value);
        Assert.Equal("failed", HostedOutcome.Parse("""{"state":"failed","detail":""}""").Value.Reason().Value);
    }

    [Fact]
    public void A_long_report_is_cut_to_one_status_line()
    {
        var words = string.Concat(Enumerable.Repeat("word ", 200));
        var json = """{"state":"done","output":{"result":"WORDS"}}""".Replace("WORDS", words);
        var reason = HostedOutcome.Parse(json).Value.Reason().Value;

        Assert.True(reason.Length <= HostedOutcome.MaxLength);
        Assert.EndsWith("…", reason);
    }

    [Fact]
    public void A_record_with_nothing_to_say_has_no_reason()
    {
        Assert.True(HostedOutcome.Parse("""{"state":"working","detail":""}""").Value.Reason().HasNoValue);
        Assert.True(HostedOutcome.Parse("""{"detail":"no state"}""").HasNoValue);
        Assert.True(HostedOutcome.Parse("not json").HasNoValue);
    }

    // The short id came from a process's output and becomes part of a path: anything but letters and digits is refused, so
    // "..\x" cannot read a file outside the jobs folder.
    [Fact]
    public void Only_a_plain_short_id_is_looked_up()
    {
        var root = Path.Combine(Path.GetTempPath(), "deskbar-outcome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "jobs", "04cf0613"));
        File.WriteAllText(Path.Combine(root, "jobs", "04cf0613", "state.json"), """{"state":"failed","detail":"exit 1"}""");
        File.WriteAllText(Path.Combine(root, "state.json"), """{"state":"failed","detail":"outside"}""");
        try
        {
            var jobs = Path.Combine(root, "jobs");
            Assert.Equal("failed: exit 1", HostedOutcome.Of(jobs, "04cf0613").Value.Reason().Value);
            Assert.True(HostedOutcome.Of(jobs, "..").HasNoValue);
            Assert.True(HostedOutcome.Of(jobs, "missing1").HasNoValue);
            Assert.True(HostedOutcome.Of(jobs, "").HasNoValue);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Only_done_stopped_and_failed_are_final()
    {
        Assert.True(new HostedOutcome("done", null, null).IsFinal);
        Assert.True(new HostedOutcome("stopped", null, null).IsFinal);
        Assert.True(new HostedOutcome("failed", null, null).IsFinal);
        Assert.False(new HostedOutcome("working", "checking", null).IsFinal);
        Assert.False(new HostedOutcome("blocked", "asks", null).IsFinal);
    }
}
