using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.App.Remote;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Hosting;

namespace Deskbar.Windows.Tests;

// A COMMENT FOR A SESSION THIS PC HOSTS COMPACTS A BIG, COLD ONE FIRST (Deskbar task 1a65ab5d, HostedSessionActs.
// CompactedFirst). In this class for its rig: the same fake `claude` and virtual clock. The acts themselves are async
// methods with no scheduler of their own, so Finish moves the clock on until the act has answered.
public partial class ClaudeSessionsTests
{
    const string HostedFolder = @"E:\repos\Work";

    static CommentInbox InboxOf(Rig rig) => new(Path.Combine(rig.Home, "inbox"), () => DateTimeOffset.UtcNow);

    static HostedSessionActs ActsOf(Rig rig, CommentInbox inbox)
    {
        Result<IAttachedTerminal> NoTerminal(string shortId, string? folder) => Result.Failure<IAttachedTerminal>("no terminal in a test");
        return new(rig.Begin(), inbox, work => work(), (_, _) => 1,
            new ScreenPresser(_ => Task.FromResult(Result.Failure<string>("no screen in a test")), NoTerminal),
            NoTerminal, _ => Maybe<string>.None, rig.Traces.Add, () => rig.Clock.Now);
    }

    static HostedActRequest CommentFor(string sessionId, string text) =>
        new(HostedActKind.Comment, sessionId, Maybe.From(sessionId[..8]), HostedFolder, text, TaskId: Guid.NewGuid(), Wake: "deploy-notice");

    // A quarter of a second of the virtual clock at a time, with a real pause for continuations that hop to the pool.
    static async Task<T> Finish<T>(Rig rig, Task<T> work)
    {
        for (var turn = 0; turn < 2000 && !work.IsCompleted; turn++)
        {
            rig.Run(TimeSpan.FromMilliseconds(250));
            await Task.Delay(1);
        }
        Assert.True(work.IsCompleted, "the act did not answer");
        return await work;
    }

    static string Prompt(Call resume) => resume.Arguments[^1];

    // The session of the report: ended, 200K tokens, idle for longer than its cache lives.
    [Fact]
    public async Task A_comment_compacts_a_big_cold_hosted_session_before_it_resumes_it()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        var acts = ActsOf(rig, InboxOf(rig));

        var done = await Finish(rig, acts.Carry(CommentFor(id, "It is deployed.")));

        Assert.Equal(HostedActRoad.Resumed, done.Value.Road);
        var compaction = Assert.Single(rig.Cli.Compactions);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(HostedFolder, compaction.Folder);
        // The resumed turn's wake is stamped after the compaction's own entry, and no later than the resume.
        var begun = (await done.Value.TurnBegun!).Value;
        Assert.InRange(begun, compaction.At, resume.At);
        Assert.True(rig.Cli.Calls.IndexOf(compaction) < rig.Cli.Calls.IndexOf(resume));
        Assert.Contains("It is deployed.", Prompt(resume));
    }

    // A resume that was refused started no turn, so the next comment is planned afresh: it used to go into the inbox for a
    // minute, where nobody read it (Deskbar task 16693cca).
    [Fact]
    public async Task A_comment_right_after_a_refused_resume_resumes_the_session()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 1_000, Origin - TimeSpan.FromMinutes(10), cutOff: false);
        rig.Cli.Resume = _ => Result.Failure<string>("the folder is gone");
        var acts = ActsOf(rig, InboxOf(rig));

        var refused = await Finish(rig, acts.Carry(CommentFor(id, "first words")));
        rig.Cli.Resume = null;
        var second = await Finish(rig, acts.Carry(CommentFor(id, "second words")));

        Assert.True(refused.IsFailure);
        Assert.Equal(HostedActRoad.Resumed, second.Value.Road);
        Assert.Contains("second words", Prompt(rig.Cli.Resumes[^1]));
    }

    // Ended at its time limit, `claude` may have started the turn all the same: the next comment waits in the inbox, since a
    // second resume would be a second copy.
    [Fact]
    public async Task A_comment_right_after_a_resume_that_timed_out_starts_no_second_copy()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 1_000, Origin - TimeSpan.FromMinutes(10), cutOff: false);
        rig.Cli.Resume = _ => Result.Failure<string>("claude timed out after 30 s and was ended.");
        var acts = ActsOf(rig, InboxOf(rig));

        await Finish(rig, acts.Carry(CommentFor(id, "first words")));
        var second = await Finish(rig, acts.Carry(CommentFor(id, "second words")));

        Assert.Equal(HostedActRoad.Inbox, second.Value.Road);
        Assert.Single(rig.Cli.Resumes);
    }

    // Idle with a live waiter, the inbox road would hand it the comment on the whole cold conversation: stopped instead.
    [Fact]
    public async Task A_comment_stops_and_compacts_an_idle_big_cold_hosted_session_with_a_live_waiter()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted"));
        var inbox = InboxOf(rig);
        Assert.True(inbox.Register(id).IsSuccess);
        var acts = ActsOf(rig, inbox);

        var done = await Finish(rig, acts.Carry(CommentFor(id, "It is deployed.")));

        Assert.Equal(HostedActRoad.StoppedAndResumed, done.Value.Road);
        var calls = rig.Cli.Calls;
        Assert.True(calls.IndexOf(Assert.Single(rig.Cli.Stops)) < calls.IndexOf(Assert.Single(rig.Cli.Compactions)));
        Assert.True(calls.IndexOf(rig.Cli.Compactions[0]) < calls.IndexOf(Assert.Single(rig.Cli.Resumes)));
    }

    // Warm, the live waiter takes the comment as before: no stop, no compaction, no resume.
    [Fact]
    public async Task A_comment_for_a_warm_hosted_session_goes_to_its_waiter()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(10), cutOff: false);
        rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted"));
        var inbox = InboxOf(rig);
        Assert.True(inbox.Register(id).IsSuccess);
        var acts = ActsOf(rig, inbox);

        var done = await Finish(rig, acts.Carry(CommentFor(id, "It is deployed.")));

        Assert.Equal(HostedActRoad.Inbox, done.Value.Road);
        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Compactions);
        Assert.Empty(rig.Cli.Resumes);
    }

    // The compaction's own `claude -p` run is listed under the session's id, busy (measured 2026-12-22). A comment that
    // comes meanwhile, even one meant for a running turn, starts no second copy and goes along with the resume.
    [Fact]
    public async Task A_comment_during_the_compaction_goes_along_with_the_resume()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        // Longer than Settle, so only the compaction itself holds the second comment back.
        rig.Cli.CompactTakes = Seconds(120);
        rig.Cli.Compact = (_, _) =>
        {
            rig.Cli.Listed.Clear();
            rig.Cli.Busy.Clear();
            return Result.Success("");
        };
        var acts = ActsOf(rig, InboxOf(rig));

        var first = acts.Carry(CommentFor(id, "first words"));
        await UntilCompacting(rig);
        rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted", Kind: "interactive"));
        rig.Cli.Busy.Add(id);
        rig.Run(Seconds(70));
        // The compaction is no turn: a pause meant only for a running turn is refused, and so is a Stop.
        Assert.True((await Finish(rig, acts.Carry(CommentFor(id, "pause") with { TurnAgeMs = 1000, IntoTurnOnly = true }))).IsFailure);
        Assert.True((await Finish(rig, acts.Carry(CommentFor(id, "") with { Kind = HostedActKind.Stop }))).IsFailure);
        Assert.True((await Finish(rig, acts.Carry(CommentFor(id, "OK?") with { Kind = HostedActKind.KeepWarm }))).IsFailure);
        Assert.Empty(rig.Cli.Stops);
        var second = await Finish(rig, acts.Carry(CommentFor(id, "second words") with { TurnAgeMs = 1000 }));
        Assert.False(first.IsCompleted);
        var done = await Finish(rig, first);

        Assert.Equal(HostedActRoad.Inbox, second.Value.Road);
        Assert.Equal(HostedActRoad.Resumed, done.Value.Road);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Contains("first words", Prompt(resume));
        Assert.Contains("second words", Prompt(resume));
        Assert.Single(rig.Cli.Compactions);
    }

    // Ended while it is compacted: nothing brings it back.
    [Fact]
    public async Task A_hosted_session_ended_during_the_compaction_is_not_resumed()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        rig.Cli.CompactTakes = Seconds(40);
        var acts = ActsOf(rig, InboxOf(rig));

        var comment = acts.Carry(CommentFor(id, "It is deployed."));
        await UntilCompacting(rig);
        var ended = await Finish(rig, acts.Carry(CommentFor(id, "") with { Kind = HostedActKind.End }));
        var done = await Finish(rig, comment);

        Assert.True(ended.IsSuccess);
        Assert.True(done.IsFailure);
        Assert.Empty(rig.Cli.Resumes);
    }

    // A failed compaction costs the comment nothing: the resume goes as it always did.
    [Fact]
    public async Task A_hosted_session_whose_compaction_fails_is_resumed_all_the_same()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        rig.Cli.Compact = (_, _) => Result.Failure<string>("claude timed out after 300 s and was ended.");
        var acts = ActsOf(rig, InboxOf(rig));

        var done = await Finish(rig, acts.Carry(CommentFor(id, "It is deployed.")));

        Assert.Equal(HostedActRoad.Resumed, done.Value.Road);
        Assert.Single(rig.Cli.Compactions);
        Assert.Single(rig.Cli.Resumes);
    }

    // Ticked "stop and send": an idle cold session is not typed into, which would resend its whole conversation.
    [Fact]
    public async Task A_ticked_comment_compacts_an_idle_big_cold_hosted_session()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted"));
        var inbox = InboxOf(rig);
        Assert.True(inbox.Register(id).IsSuccess);
        var acts = ActsOf(rig, inbox);

        var done = await Finish(rig, acts.Carry(CommentFor(id, "It is deployed.") with { StopsTurn = true }));

        Assert.Equal(HostedActRoad.RestartedForComment, done.Value.Road);
        Assert.Single(rig.Cli.Compactions);
        Assert.Contains("It is deployed.", Prompt(Assert.Single(rig.Cli.Resumes)));
    }

    // A refused stop loses nothing: the words wait in the inbox and the next comment, sent at once, takes them along.
    [Fact]
    public async Task A_hosted_session_that_cannot_be_stopped_keeps_the_comment_for_the_next_one()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted"));
        var inbox = InboxOf(rig);
        Assert.True(inbox.Register(id).IsSuccess);
        rig.Cli.Stop = _ => Result.Failure<string>("the daemon did not answer");
        var acts = ActsOf(rig, inbox);

        var refused = await Finish(rig, acts.Carry(CommentFor(id, "first words")));
        rig.Cli.Stop = null;
        var done = await Finish(rig, acts.Carry(CommentFor(id, "second words")));

        Assert.True(refused.IsFailure);
        Assert.Equal(HostedActRoad.StoppedAndResumed, done.Value.Road);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Contains("first words", Prompt(resume));
        Assert.Contains("second words", Prompt(resume));
    }

    // Brought back while it was compacted (its window opened, say): never a second copy beside it. Idle, it is stopped once
    // more and resumed with the comment; in a turn, the comment waits in its inbox.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hosted_session_that_came_back_during_the_compaction_gets_no_copy(bool busy)
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);
        rig.Cli.Compact = (_, _) =>
        {
            rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted"));
            if (busy) rig.Cli.Busy.Add(id);
            return Result.Success("");
        };
        var inbox = InboxOf(rig);
        var acts = ActsOf(rig, inbox);

        var done = await Finish(rig, acts.Carry(CommentFor(id, "It is deployed.")));

        Assert.Equal(busy ? HostedActRoad.Inbox : HostedActRoad.Resumed, done.Value.Road);
        Assert.Equal(busy ? 0 : 1, rig.Cli.Stops.Count);
        Assert.Equal(busy ? 0 : 1, rig.Cli.Resumes.Count);
        Assert.Equal(busy, inbox.Unread(id));
        Assert.NotNull(done.Value.TurnBegun);
    }

    static async Task UntilCompacting(Rig rig)
    {
        for (var turn = 0; turn < 400 && rig.Cli.Compactions.Count == 0; turn++)
        {
            rig.Run(TimeSpan.FromMilliseconds(10));
            await Task.Delay(1);
        }
        Assert.Single(rig.Cli.Compactions);
    }

    // A session moved to this server (Deskbar task 7fa337d4) goes by the same rule: cold and big it is compacted before its
    // resume; warm it is not, since its cache survives the move.
    [Theory]
    [InlineData(200_000, 102, true)]
    [InlineData(200_000, 10, false)]
    [InlineData(100_000, 102, false)]
    public async Task A_moved_session_is_compacted_only_when_big_and_cold(long prompt, int idleMinutes, bool compacts)
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, prompt, Origin - TimeSpan.FromMinutes(idleMinutes), cutOff: false);

        var ran = await Finish(rig, rig.Begin().CompactMoved(Guid.NewGuid(), id, HostedFolder));

        Assert.Equal(compacts, ran.Value);
        Assert.Equal(compacts ? 1 : 0, rig.Cli.Compactions.Count);
        Assert.Empty(rig.Cli.Resumes);
    }

    // It ran on this server before, in another folder, and its old copy's place is remembered: the copy the move just
    // brought is the one judged.
    [Fact]
    public async Task A_moved_session_is_judged_by_the_transcript_the_move_brought()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid().ToString();
        const string before = @"E:\repos\Before";
        var old = ClaudeTranscript.PathOf(rig.Home, before, id);
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, """{"type":"user","message":{"role":"user","content":"start"}}""");
        var sessions = rig.Begin();
        Assert.Equal(old, sessions.TranscriptOf(new TaskSession(id, before, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None)).Value);
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(102), cutOff: false);

        Assert.True((await Finish(rig, sessions.CompactMoved(Guid.NewGuid(), id, HostedFolder))).Value);

        Assert.Equal(HostedFolder, Assert.Single(rig.Cli.Compactions).Folder);
    }
}
