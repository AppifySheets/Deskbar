using Deskbar.Core.Control;

namespace Deskbar.Core.Tests.Control;

// Deskbar-reports #110 and #111: a command waiting on a stalled UI thread held the control pipe's one instance for minutes.
// PipeHold caps the hold and hands the rest to a Pending ticket; PipeHolder is the note a busy client reads.
public class PipeHoldTests
{
    static readonly ControlReply Deferred = new(ControlReply.Pending, "ticket 1000");

    [Fact]
    public async Task A_reply_within_the_hold_goes_back_as_it_is()
    {
        Task<ControlReply>? handedOn = null;
        var reply = await PipeHold.Within(Task.FromResult(new ControlReply(ControlReply.Ok, "done")), TimeSpan.FromSeconds(2),
            rest => { handedOn = rest; return Deferred; }, _ => new TaskCompletionSource().Task);

        Assert.Equal("done", reply.Output);
        Assert.Null(handedOn);
    }

    [Fact]
    public async Task A_command_past_its_hold_is_answered_pending_and_its_answer_still_comes()
    {
        var running = new TaskCompletionSource<ControlReply>();
        Task<ControlReply>? handedOn = null;

        var reply = await PipeHold.Within(running.Task, TimeSpan.FromSeconds(2), rest => { handedOn = rest; return Deferred; }, _ => Task.CompletedTask);

        Assert.Same(Deferred, reply);
        Assert.NotNull(handedOn);
        Assert.False(handedOn!.IsCompleted);
        running.SetResult(new ControlReply(ControlReply.Ok, "late"));
        Assert.Equal("late", (await handedOn).Output);
    }

    // A command whose own reply is late (ControlReply.Later) and that also missed its hold: the ticket waits for the final
    // answer, never the half answer, which would reach the caller as a Pending it cannot read.
    [Fact]
    public async Task A_late_reply_past_its_hold_is_followed_to_its_final_answer()
    {
        var running = new TaskCompletionSource<ControlReply>();
        var final = new TaskCompletionSource<ControlReply>();
        Task<ControlReply>? handedOn = null;

        await PipeHold.Within(running.Task, TimeSpan.FromSeconds(2), rest => { handedOn = rest; return Deferred; }, _ => Task.CompletedTask);
        running.SetResult(new ControlReply(ControlReply.Ok, "first") { Later = final.Task });
        Assert.False(handedOn!.IsCompleted);
        final.SetResult(new ControlReply(ControlReply.Failed, "refused"));

        Assert.Equal("refused", (await handedOn).Output);
    }

    [Fact]
    public void A_hook_is_held_briefly_and_the_comment_waiter_like_a_command()
    {
        Assert.Equal((PipeHold.HookHold, PipeHold.HookBudget), PipeHold.For(["claude-hook", "--json", "{}"]));
        Assert.Equal((PipeHold.CommandHold, PipeHold.CommandBudget), PipeHold.For(["claude-wait", "--json", "{}"]));
        Assert.Equal((PipeHold.CommandHold, PipeHold.CommandBudget), PipeHold.For(["task", "show", "x"]));
        // A hook's total stays within the 5 s it had: hold, budget and the client's 2 s grace.
        Assert.True(PipeHold.HookHold + PipeHold.HookBudget + TimeSpan.FromSeconds(2) <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_note_reads_back_as_it_was_written()
    {
        var since = DateTimeOffset.FromUnixTimeMilliseconds(1_765_000_000_000);
        var note = new PipeHolder.Note(PipeHolder.Stage.Running, since, 4242, "task show 9ce4f43b");

        Assert.Equal(note, PipeHolder.Decode(PipeHolder.Encode(note)).Value);
    }

    [Fact]
    public void A_note_keeps_to_one_short_line()
    {
        var note = new PipeHolder.Note(PipeHolder.Stage.Running, DateTimeOffset.UnixEpoch, 1, "task\tshow\nx" + new string('a', 500));
        var read = PipeHolder.Decode(PipeHolder.Encode(note)).Value;

        Assert.DoesNotContain('\n', read.Command);
        Assert.DoesNotContain('\t', read.Command);
        Assert.True(read.Command.Length <= 201);
    }

    [Fact]
    public void Text_that_is_not_a_note_reads_as_none()
    {
        Assert.True(PipeHolder.Decode("").HasNoValue);
        Assert.True(PipeHolder.Decode("Running\tsoon\t1\tx").HasNoValue);
    }

    [Fact]
    public void The_busy_sentence_names_the_command_and_how_long_it_has_held_the_pipe()
    {
        var since = new DateTimeOffset(2026, 12, 14, 11, 7, 3, TimeSpan.Zero);
        var running = PipeHolder.Describe(new PipeHolder.Note(PipeHolder.Stage.Running, since, 1, "task join x"), since.AddSeconds(250));
        var idle = PipeHolder.Describe(new PipeHolder.Note(PipeHolder.Stage.Idle, since, 1, ""), since.AddSeconds(30));

        Assert.Contains("`task join x` has held it since", running);
        Assert.Contains("4 min 10 s ago", running);
        Assert.Contains("control loop is stuck", idle);
    }
}
