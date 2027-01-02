using System.IO;
using Deskbar.App.Remote;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Hosting;

namespace Deskbar.Windows.Tests;

// A KEEP-WARM ROUND NOBODY ANSWERS IS STOPPED WHEN THE CACHE EXPIRES (Deskbar task d58aa7c7, ClaudeSessions.
// StopWhenCold): Claude Code retries a lost connection for many minutes, and an answer after the hour pays for the whole
// conversation again. Through the hosted acts, whose rounds the report was about.
public partial class ClaudeSessionsTests
{
    sealed record HostedRoundRun(HostedSessionActs Acts, CommentInbox Inbox, string SessionId, HostedActRequest Request);

    // A session idle for 50 minutes gets a round through its waiter, which hands it over: the prompt is in the transcript
    // and the inbox is empty again. Then the client gives the round up after its five minutes.
    static async Task<HostedRoundRun> UnansweredRound(Rig rig)
    {
        var id = Guid.NewGuid().ToString();
        BigTranscript(rig, id, 200_000, Origin - TimeSpan.FromMinutes(50), cutOff: false);
        rig.Cli.Listed.Add(new Row(id, HostedFolder, "hosted"));
        var inbox = InboxOf(rig);
        Assert.True(inbox.Register(id).IsSuccess);
        var acts = ActsOf(rig, inbox);
        var request = CommentFor(id, SessionBriefing.KeepWarm(Guid.NewGuid())) with { Kind = HostedActKind.KeepWarm };

        Assert.Equal(HostedActRoad.Inbox, (await Finish(rig, acts.Carry(request))).Value.Road);
        Assert.True(inbox.Take(id).HasValue);
        Assert.False(inbox.Waiting(id));
        Append(rig, id, System.Text.Json.JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = request.Text } }));
        rig.Run(KeepWarm.ReplyWithin);
        return new(acts, inbox, id, request);
    }

    static void Append(Rig rig, string sessionId, string line) =>
        File.AppendAllLines(ClaudeTranscript.PathOf(rig.Home, HostedFolder, sessionId), [line]);

    static async Task End(Rig rig, HostedRoundRun run)
    {
        // The real three seconds the reply is looked for (KeepWarm.ReplyOf) must not move the virtual clock to the expiry.
        var ended = await run.Acts.Carry(run.Request with { Kind = HostedActKind.KeepWarmEnd, Text = "" });
        Assert.True(ended.IsSuccess);
        rig.Run(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task An_unanswered_hosted_round_is_stopped_when_its_cache_expires_and_not_before()
    {
        using var rig = new Rig();
        var run = await UnansweredRound(rig);
        await End(rig, run);

        rig.Run(TimeSpan.FromMinutes(3));
        Assert.Empty(rig.Cli.Stops);

        rig.Run(TimeSpan.FromMinutes(3));
        Assert.Equal(run.SessionId[..8], Assert.Single(rig.Cli.Stops).Arguments[1]);
    }

    // As cb1a4bd5 on 2027-01-01: its retry got through 59 minutes after its last call, and read the cache.
    [Fact]
    public async Task A_hosted_round_answered_late_but_warm_is_left_alone()
    {
        using var rig = new Rig();
        var run = await UnansweredRound(rig);
        await End(rig, run);

        rig.Run(TimeSpan.FromMinutes(3));
        Append(rig, run.SessionId, """{"type":"assistant","message":{"role":"assistant","stop_reason":"end_turn"}}""");
        rig.Run(TimeSpan.FromMinutes(30));

        Assert.Empty(rig.Cli.Stops);
    }

    // A ticked comment stops and resumes the session right before the expiry: the comment is only in the resume's prompt,
    // not in the inbox and not yet in the transcript, so a stop would lose it.
    [Fact]
    public async Task An_unanswered_hosted_round_a_comment_just_resumed_is_left_alone()
    {
        using var rig = new Rig();
        var run = await UnansweredRound(rig);
        await End(rig, run);

        rig.Run(TimeSpan.FromMinutes(4.5));
        var sent = await Finish(rig, run.Acts.Carry(CommentFor(run.SessionId, "The user's words") with { StopsTurn = true }));
        Assert.True(sent.IsSuccess);
        Assert.Contains("The user's words", Prompt(Assert.Single(rig.Cli.Resumes)));
        var stops = rig.Cli.Stops.Count;
        rig.Run(TimeSpan.FromMinutes(30));

        Assert.Equal(stops, rig.Cli.Stops.Count);
    }

    // A comment waits for the turn's end: the session has work to do, cold or not.
    [Fact]
    public async Task An_unanswered_hosted_round_with_a_comment_waiting_is_left_alone()
    {
        using var rig = new Rig();
        var run = await UnansweredRound(rig);
        await End(rig, run);

        Assert.True(run.Inbox.Deliver(run.SessionId, "The user's words").IsSuccess);
        rig.Run(TimeSpan.FromMinutes(30));

        Assert.Empty(rig.Cli.Stops);
    }
}
