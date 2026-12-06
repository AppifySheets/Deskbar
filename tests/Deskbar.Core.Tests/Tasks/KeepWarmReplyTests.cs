using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// A keep-warm round's reply is looked for more than once (task 6020125a, KeepWarm.ReplyOf): Claude Code runs the turn's
// Stop hook before it writes the reply's line to the transcript, so a single read at the hook never found it.
public class KeepWarmReplyTests
{
    static readonly DateTimeOffset Sent = new(2026, 12, 5, 20, 18, 33, TimeSpan.Zero);

    // The round's prompt line, then its reply's line as Claude Code writes it: the shape of a real transcript's lines
    // (session b70c56df, 2026-12-05), with the reply timestamped 2.4 s before the Stop hook that came before it.
    const string Prompt =
        """{"type":"user","message":{"role":"user","content":"Reply with the single word OK"},"timestamp":"2026-12-05T20:18:33.900Z"}""";
    const string Reply =
        """{"type":"assistant","message":{"id":"msg_1","model":"claude-opus-5-5","role":"assistant","content":[{"type":"text","text":"OK"}],"usage":{"input_tokens":3,"cache_creation_input_tokens":120,"cache_read_input_tokens":143796,"output_tokens":4}},"timestamp":"2026-12-05T20:18:35.431Z"}""";

    // What the App reads: the first call after the round went, from whatever the transcript holds at that moment.
    static Func<Maybe<UsageCall>> Reader(Func<IReadOnlyList<string>> transcript) =>
        () => ResumeCompaction.FirstCallAfter(transcript(), Sent);

    static List<Maybe<UsageCall>> Watch(IObservable<Maybe<UsageCall>> look, out Func<bool> done)
    {
        var seen = new List<Maybe<UsageCall>>();
        var completed = false;
        look.Subscribe(seen.Add, () => completed = true);
        done = () => completed;
        return seen;
    }

    [Fact]
    public void A_reply_already_in_the_file_is_found_at_once()
    {
        var clock = new TestScheduler();
        var seen = Watch(KeepWarm.ReplyOf(Reader(() => [Prompt, Reply]), clock), out var done);

        clock.AdvanceBy(1);

        var reply = Assert.Single(seen);
        Assert.Equal(143796, reply.Value.Read);
        Assert.False(KeepWarm.Missed(reply.Value));
        Assert.True(done());
    }

    [Fact]
    public void A_reply_written_after_the_Stop_hook_is_found_on_a_later_read()
    {
        // The measured case: the line lands about 190 ms after the hook, so the first read sees only the prompt.
        var clock = new TestScheduler();
        var lines = new List<string> { Prompt };
        var seen = Watch(KeepWarm.ReplyOf(Reader(() => lines.ToList()), clock), out var done);

        clock.AdvanceBy(1);
        Assert.Empty(seen);
        Assert.False(done());

        lines.Add(Reply);
        clock.AdvanceBy(KeepWarm.ReplyLineEvery.Ticks);

        var reply = Assert.Single(seen);
        Assert.Equal(143796, reply.Value.Read);
        Assert.True(done());
    }

    [Fact]
    public void A_reply_never_written_is_None_once_the_window_has_passed()
    {
        var clock = new TestScheduler();
        var reads = 0;
        var seen = Watch(KeepWarm.ReplyOf(() => { reads++; return Maybe<UsageCall>.None; }, clock), out var done);

        clock.AdvanceBy(KeepWarm.ReplyLineWithin.Ticks - 1);
        Assert.Empty(seen);

        clock.AdvanceBy(KeepWarm.ReplyLineEvery.Ticks);

        Assert.True(Assert.Single(seen).HasNoValue);
        Assert.True(done());
        Assert.Equal((int)(KeepWarm.ReplyLineWithin.Ticks / KeepWarm.ReplyLineEvery.Ticks) + 1, reads);
    }

    [Fact]
    public void A_read_that_throws_does_not_end_the_look()
    {
        // A transcript locked for a moment: the next read still finds the reply.
        var clock = new TestScheduler();
        var reads = 0;
        var seen = Watch(KeepWarm.ReplyOf(() => ++reads == 1 ? throw new IOException("locked") : Reader(() => [Prompt, Reply])(), clock),
            out var done);

        clock.AdvanceBy(1);
        Assert.Empty(seen);

        clock.AdvanceBy(KeepWarm.ReplyLineEvery.Ticks);

        Assert.True(Assert.Single(seen).HasValue);
        Assert.True(done());
    }
}
