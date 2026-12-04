using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// What the usage meter's last attempt came to (UsageAttempt, Deskbar-reports #31): a bar with no limits says why, and so
// do `deskbar usage` and the debug dump.
public class UsageAttemptTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");
    static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 10, 21, TimeSpan.Zero);

    // The measured stream (UsageLimitSignsTests.StreamAnswer), with the two init fields Claude Code 2.1.336 printed on
    // Petre's machine on 2026-12-04.
    static readonly string Stream = UsageLimitSignsTests.StreamAnswer.Replace(
        "\"model\":\"claude-haiku-5-5\"}", "\"model\":\"claude-haiku-5-5\",\"apiKeySource\":\"none\",\"claude_code_version\":\"2.1.336\"}");

    // The same stream with no rate_limit_event line: what a machine whose bar shows no limits could be getting.
    static readonly string NoEvent = string.Join("\n", Stream.Split('\n').Where(line => !line.Contains("rate_limit_event")));

    static UsageAttempt AttemptOf(string output) =>
        UsageAttempt.Of(Now, "Deskbar started", output, UsageMeter.Parse(output, Now).HasValue);

    [Fact]
    public void A_stream_with_the_event_is_a_read_naming_the_version_and_key_source()
    {
        var attempt = AttemptOf(Stream);

        Assert.Equal(UsageAttemptOutcome.Read, attempt.Outcome);
        Assert.Equal("2.1.336", attempt.Version);
        Assert.Equal("none", attempt.KeySource);
    }

    [Fact]
    public void The_init_line_is_not_kept_in_the_tail()
    {
        var attempt = AttemptOf(Stream);

        Assert.DoesNotContain("\"init\"", attempt.Tail);
        Assert.DoesNotContain("C:\\\\Temp", attempt.Tail);
        Assert.Contains("rate_limit_event", attempt.Tail);
    }

    [Fact]
    public void A_stream_without_the_event_is_no_event() =>
        Assert.Equal(UsageAttemptOutcome.NoEvent, AttemptOf(NoEvent).Outcome);

    [Fact]
    public void An_event_with_no_window_is_no_window()
    {
        var output = Stream.Replace("\"unifiedWindows\"", "\"other\"").Replace("\"rateLimitType\":\"five_hour\"", "\"rateLimitType\":\"other\"");

        Assert.Equal(UsageAttemptOutcome.NoWindow, AttemptOf(output).Outcome);
    }

    [Fact]
    public void A_failure_keeps_the_error_and_names_no_version()
    {
        var attempt = UsageAttempt.Failure(Now, "Deskbar started", "claude was not found");

        Assert.Equal(UsageAttemptOutcome.Failed, attempt.Outcome);
        Assert.Equal("claude was not found", attempt.Tail);
        Assert.Equal("", attempt.Version);
    }

    // Review of the fix: ClaudeCli.Run returns a Failure (not an exception) when Claude Code is not found, times out or
    // exits non-zero, and that must not read as "no rate_limit_event".
    [Fact]
    public void A_failed_cli_call_is_failed_not_no_event()
    {
        var attempt = UsageAttempt.Of(Now, "Deskbar started", "Claude Code was not found", read: false, failed: true);

        Assert.Equal(UsageAttemptOutcome.Failed, attempt.Outcome);
        Assert.Contains("Claude Code was not found", UsageAttempts.MissingLine(null, attempt, Zone).Value.Tip);
    }

    [Fact]
    public void A_failed_call_that_still_printed_the_event_is_a_read() =>
        Assert.Equal(UsageAttemptOutcome.Read, UsageAttempt.Of(Now, "Deskbar started", Stream, read: true, failed: true).Outcome);

    [Fact]
    public void A_long_output_keeps_only_its_end()
    {
        var attempt = UsageAttempt.Failure(Now, "Deskbar started", new string('a', 2000) + " the error at the end");

        Assert.Equal(UsageAttempt.TailLength + 3, attempt.Tail.Length);
        Assert.StartsWith("...", attempt.Tail);
        Assert.EndsWith("the error at the end", attempt.Tail);
    }

    // --- the bar's line ---------------------------------------------------------------------------------------------------

    [Fact]
    public void No_reading_and_a_failed_attempt_reads_5h_question_mark_and_says_why()
    {
        var line = UsageAttempts.MissingLine(null, AttemptOf(NoEvent), Zone).Value;

        Assert.Equal("5h ?", line.Left);
        Assert.Equal("", line.Right);
        Assert.Equal(UsageLevel.Calm, line.Level);
        Assert.Contains("16:10:21", line.Tip);
        Assert.Contains("no usage figures", line.Tip);
        Assert.Contains("Claude Code 2.1.336, API key source none", line.Tip);
    }

    [Fact]
    public void Nothing_shows_before_the_first_attempt() =>
        Assert.True(UsageAttempts.MissingLine(null, null, Zone).HasNoValue);

    [Fact]
    public void Nothing_shows_when_a_reading_is_kept()
    {
        var reading = UsageMeter.Parse(Stream, Now).Value;

        Assert.True(UsageAttempts.MissingLine(reading, AttemptOf(NoEvent), Zone).HasNoValue);
    }

    [Fact]
    public void A_reading_with_no_window_counts_as_none() =>
        Assert.Equal("5h ?", UsageAttempts.MissingLine(new UsageReading(null, null), AttemptOf(NoEvent), Zone).Value.Left);

    // --- the dump -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_dump_says_there_was_no_attempt()
    {
        var text = UsageAttempts.Describe(null, null, Now, Zone);

        Assert.Contains("reading kept               none", text);
        Assert.Contains("none since Deskbar started", text);
    }

    [Fact]
    public void The_dump_names_the_attempt_and_what_it_printed()
    {
        var text = UsageAttempts.Describe(null, AttemptOf(NoEvent), Now, Zone);

        Assert.Contains("16:10:21 (Deskbar started): NoEvent", text);
        Assert.Contains("claude code version        2.1.336", text);
        Assert.Contains("api key source             none", text);
        Assert.Contains("\"result\":\"OK\"", text);
    }
}
