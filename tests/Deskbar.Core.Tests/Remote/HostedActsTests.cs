using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// Remote sessions step 5, part A: the client's comments, stops and ends for a hosted session cross the link as HostedAct and
// come back as HostedActDone. The client's queue resends until the answer comes; the server's ledger carries an act out once.
public sealed class HostedActsTests
{
    static readonly DateTimeOffset At = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid Server = Guid.Parse("11111111-2222-3333-4444-555555555555");
    static readonly Guid Other = Guid.Parse("66666666-7777-8888-9999-000000000000");
    static readonly Guid TaskId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    static PendingAct Act(string kind = HostedActKind.Comment, Guid? server = null, DateTimeOffset? queued = null) =>
        new(new HostedAct(Guid.NewGuid(), TaskId, "session-1", kind, "hello"), server ?? Server, [], queued ?? At, queued ?? At);

    // Deskbar task a1580e20: the screen on an act's answer and a row's dialog wait cross the link, and an older server's
    // frames, which have neither, read as none.
    [Fact]
    public void The_screen_and_the_dialog_wait_survive_a_round_trip()
    {
        var done = new HostedActDone(Guid.NewGuid(), HostedActRoad.Pressed, null) { Screen = "  ❯ Continue\n    Go Back\n  enter to confirm" };
        var rows = new HostedRows([new HostedRow(TaskId, HostedState.Running, "abcd1234", "session-1", false, null, At) { Waiting = true }]);
        Assert.Equal((done.Screen, (bool?)true),
            (((HostedActDone)LinkJson.Read(LinkJson.Write(done)).Value).Screen, ((HostedRows)LinkJson.Read(LinkJson.Write(rows)).Value).Rows[0].Waiting));
        Assert.Equal(((string?)null, (bool?)null),
            (((HostedActDone)LinkJson.Read(LinkJson.Write(new HostedActDone(Guid.NewGuid(), HostedActRoad.Inbox, null))).Value).Screen,
             ((HostedRows)LinkJson.Read(LinkJson.Write(new HostedRows([new HostedRow(TaskId, HostedState.Running, "abcd1234", "session-1", false, null, At)]))).Value).Rows[0].Waiting));
    }

    [Fact]
    public void Both_messages_survive_a_round_trip()
    {
        LinkMessage act = new HostedAct(Guid.NewGuid(), TaskId, "session-1", HostedActKind.Comment, "a comment\nwith two lines");
        LinkMessage done = new HostedActDone(Guid.NewGuid(), HostedActRoad.Inbox, null);
        LinkMessage refused = new HostedActDone(Guid.NewGuid(), HostedActRoad.None, "the server has no record of this session any more");

        Assert.Equal(act, LinkJson.Read(LinkJson.Write(act)).Value);
        Assert.Equal(done, LinkJson.Read(LinkJson.Write(done)).Value);
        Assert.Equal(refused, LinkJson.Read(LinkJson.Write(refused)).Value);
        Assert.Contains("\"type\":\"hosted-act\"", LinkJson.Write(act));
    }

    [Fact]
    public void The_feature_has_its_own_name() => Assert.Equal("hosted-acts", LinkFeatures.HostedActs);

    [Fact]
    public void An_act_goes_only_to_a_server_that_takes_it_and_waits_for_its_answer_before_going_again()
    {
        var mine = Act();
        var theirs = Act(server: Other);
        var queue = HostedActQueue.Empty.With(mine).With(theirs);

        Assert.Equal(new[] { mine }, queue.Due(At, server => server == Server));

        var sent = queue.Sent([mine.Act.Id], At);
        Assert.Empty(sent.Due(At + TimeSpan.FromSeconds(30), server => server == Server));
        Assert.Single(sent.Due(At + HostedActQueue.Resend, server => server == Server));
    }

    [Fact]
    public void An_answer_takes_its_act_out_and_an_unknown_answer_changes_nothing()
    {
        var act = Act();
        var queue = HostedActQueue.Empty.With(act);

        var (rest, found) = queue.Answered(act.Act.Id);
        Assert.Equal(act, found.Value);
        Assert.Empty(rest.Pending);

        var (same, none) = queue.Answered(Guid.NewGuid());
        Assert.True(none.HasNoValue);
        Assert.Equal(queue, same);
    }

    [Fact]
    public void An_act_that_waited_two_days_is_given_up()
    {
        var old = Act(queued: At - HostedActQueue.GiveUp - TimeSpan.FromMinutes(1));
        var fresh = Act();

        var (kept, expired) = HostedActQueue.Empty.With(old).With(fresh).Expire(At);

        Assert.Equal(new[] { old }, expired);
        Assert.Equal(new[] { fresh }, kept.Pending);
    }

    [Fact]
    public void A_second_stop_for_the_same_session_is_seen_as_waiting()
    {
        var queue = HostedActQueue.Empty.With(Act(HostedActKind.Stop));

        Assert.True(queue.Waits("session-1", HostedActKind.Stop));
        Assert.False(queue.Waits("session-1", HostedActKind.End));
        Assert.False(queue.Waits("session-2", HostedActKind.Stop));
    }

    [Fact]
    public void The_server_carries_an_act_out_once_and_answers_a_repeat_with_the_first_answer()
    {
        var ledger = new HostedActLedger();
        var id = Guid.NewGuid();

        Assert.IsType<ActSeen.New>(ledger.Begin(id));
        Assert.IsType<ActSeen.Running>(ledger.Begin(id));

        var answer = new HostedActDone(id, HostedActRoad.Resumed, null);
        ledger.Finish(answer);

        Assert.Equal(new ActSeen.Done(answer), ledger.Begin(id));
    }

    [Fact]
    public void The_server_forgets_the_oldest_answers_past_its_keep()
    {
        var ledger = new HostedActLedger();
        var first = Guid.NewGuid();
        ledger.Begin(first);
        ledger.Finish(new HostedActDone(first, HostedActRoad.Inbox, null));
        Enumerable.Range(0, HostedActLedger.Keep).Select(_ => Guid.NewGuid()).ToList().ForEach(id =>
        {
            ledger.Begin(id);
            ledger.Finish(new HostedActDone(id, HostedActRoad.Inbox, null));
        });

        Assert.IsType<ActSeen.New>(ledger.Begin(first));
    }

    // Part B: the keep-warm facts ride on a row, and a round's reply on its end's answer.
    [Fact]
    public void Warmth_on_a_row_and_a_reply_on_an_answer_survive_a_round_trip()
    {
        var call = new Deskbar.Core.Tasks.UsageCall("k1", At, "claude-opus", 10, 0, 2_000, 150_000, 5, false);
        LinkMessage rows = new HostedRows([new HostedRow(TaskId, HostedState.Running, "abcd1234", "session-1", false, null, At)
            { Warmth = new HostedWarmth(call, 3_600_000, null) }]);
        LinkMessage done = new HostedActDone(Guid.NewGuid(), HostedActRoad.RoundEnded, null) { Reply = call };

        Assert.Equal(LinkJson.Write(rows), LinkJson.Write(LinkJson.Read(LinkJson.Write(rows)).Value));
        Assert.Equal(call, ((HostedActDone)LinkJson.Read(LinkJson.Write(done)).Value).Reply);
        Assert.Equal(TimeSpan.FromHours(1), new HostedWarmth(call, 3_600_000, null).CacheLife);
    }

    // An older server's row has no warmth, and reads as none.
    [Fact]
    public void A_row_without_warmth_reads_as_none()
    {
        var json = LinkJson.Write(new HostedRows([new HostedRow(TaskId, HostedState.Running, "abcd1234", "session-1", false, null, At)]));

        Assert.Null(((HostedRows)LinkJson.Read(json).Value).Rows[0].Warmth);
    }

    // Part B, the busy pause: the server's load rides on its rows, and a message for the running turn carries its age.
    [Fact]
    public void The_servers_load_and_a_turns_age_survive_a_round_trip()
    {
        LinkMessage rows = new HostedRows([]) { Load = new HostedLoad(90_000, "CPU 91%", false) };
        LinkMessage act = new HostedAct(Guid.NewGuid(), TaskId, "session-1", HostedActKind.Comment, "wait") { TurnAgeMs = 42_000, IntoTurnOnly = true };

        Assert.Equal(new HostedLoad(90_000, "CPU 91%", false), ((HostedRows)LinkJson.Read(LinkJson.Write(rows)).Value).Load);
        var back = (HostedAct)LinkJson.Read(LinkJson.Write(act)).Value;
        Assert.Equal(42_000, back.TurnAgeMs);
        Assert.True(back.IntoTurnOnly);
    }

    // An older server sends no load, and an older client no turn age: both read as none.
    [Fact]
    public void No_load_and_no_turn_age_read_as_none()
    {
        Assert.Null(((HostedRows)LinkJson.Read(LinkJson.Write(new HostedRows([]))).Value).Load);
        Assert.Null(((HostedAct)LinkJson.Read(LinkJson.Write(new HostedAct(Guid.NewGuid(), TaskId, "s", HostedActKind.Comment, "x"))).Value).TurnAgeMs);
    }

    // After report Deskbar-reports #166: a comment names its wake across the link, so the server records it beside the
    // session's transcript (RemoteHosting.RecordWake); an older client's act names none, and the name maps back to its reason.
    [Fact]
    public void A_comments_wake_survives_a_round_trip()
    {
        LinkMessage act = new HostedAct(Guid.NewGuid(), TaskId, "session-1", HostedActKind.Comment, "nudge") { Wake = WakeLedger.Name(WakeReason.WatchNudge) };

        var name = ((HostedAct)LinkJson.Read(LinkJson.Write(act)).Value).Wake;
        Assert.Equal(WakeReason.WatchNudge, WakeLedger.ReasonNamed(name!).GetValueOrDefault());
        Assert.Null(((HostedAct)LinkJson.Read($"{{\"type\":\"hosted-act\",\"id\":\"{Guid.NewGuid()}\",\"taskId\":\"{TaskId}\",\"sessionId\":\"s\",\"kind\":\"comment\",\"text\":\"x\"}}").Value).Wake);
    }

    // Deskbar task 9edfdc92: only the roads whose act has begun the session's turn by the time it returns make an inbox
    // comment of the same burst wait for it before the server stamps its wake (RemoteHosting.RecordWake); the inbox road
    // itself, a stop and a refusal begin none.
    [Theory]
    [InlineData(HostedActRoad.Resumed, true)]
    [InlineData(HostedActRoad.StoppedAndResumed, true)]
    [InlineData(HostedActRoad.StoppedForComment, true)]
    [InlineData(HostedActRoad.RestartedForComment, true)]
    [InlineData(HostedActRoad.EscapedForComment, true)]
    [InlineData(HostedActRoad.Restarted, true)]
    [InlineData(HostedActRoad.Inbox, false)]
    [InlineData(HostedActRoad.Stopped, false)]
    [InlineData(HostedActRoad.RoundEnded, false)]
    [InlineData(HostedActRoad.None, false)]
    public void Only_a_road_that_begins_a_turn_says_so(string road, bool begins) =>
        Assert.Equal(begins, HostedActRoad.BeginsTurn(road));

    // Deskbar task 65bc7021: the "Stop Claude's turn and send now" tick crosses the link with the comment, and the server's
    // answer says whether the resume carried messages the session had not read yet.
    [Fact]
    public void The_stop_tick_and_the_unread_answer_survive_a_round_trip()
    {
        LinkMessage act = new HostedAct(Guid.NewGuid(), TaskId, "session-1", HostedActKind.Comment, "hey") { StopsTurn = true };
        LinkMessage done = new HostedActDone(Guid.NewGuid(), HostedActRoad.StoppedForComment, null) { WithUnread = true };

        Assert.True(((HostedAct)LinkJson.Read(LinkJson.Write(act)).Value).StopsTurn);
        var back = (HostedActDone)LinkJson.Read(LinkJson.Write(done)).Value;
        Assert.Equal(HostedActRoad.StoppedForComment, back.Road);
        Assert.True(back.WithUnread);
    }

    // An older client sends no tick, so its comments take the usual road; an older server's answer carries no unread flag.
    [Fact]
    public void No_tick_and_no_unread_read_as_false()
    {
        Assert.False(((HostedAct)LinkJson.Read(LinkJson.Write(new HostedAct(Guid.NewGuid(), TaskId, "s", HostedActKind.Comment, "x"))).Value).StopsTurn);
        Assert.False(((HostedActDone)LinkJson.Read(LinkJson.Write(new HostedActDone(Guid.NewGuid(), HostedActRoad.Inbox, null))).Value).WithUnread);
    }

    // ---- Deskbar task b7135fd2: a comment for a PC that stays away continues on this one ----

    static PendingAct Comment(DateTimeOffset queued, bool sent = false) =>
        new(new HostedAct(Guid.NewGuid(), TaskId, "session-1", HostedActKind.Comment, "hello"), Server, [Guid.NewGuid()], queued,
            sent ? queued + HostedActQueue.Resend : queued);

    [Fact]
    public void A_comment_continues_here_once_its_server_was_last_heard_long_enough_ago()
    {
        var comment = Comment(At);
        var queue = HostedActQueue.Empty.With(comment);
        var heard = At - TimeSpan.FromMinutes(1);

        // Heard a minute before it was queued: a dropped link may still come back.
        Assert.Empty(queue.AwayTooLong(At + TimeSpan.FromMinutes(1), _ => false, _ => heard));
        Assert.Equal(new[] { comment }, queue.AwayTooLong(heard + HostedActQueue.AwayBeforeHere, _ => false, _ => heard));
        // Last heard hours ago: it goes at once.
        Assert.Single(queue.AwayTooLong(At, _ => false, _ => At - TimeSpan.FromHours(3)));
    }

    [Fact]
    public void A_server_never_heard_since_this_pc_started_counts_from_when_the_comment_was_queued()
    {
        var queue = HostedActQueue.Empty.With(Comment(At));

        Assert.Empty(queue.AwayTooLong(At + TimeSpan.FromMinutes(2), _ => false, _ => null));
        Assert.Single(queue.AwayTooLong(At + HostedActQueue.AwayBeforeHere, _ => false, _ => null));
    }

    [Fact]
    public void Only_the_users_comments_for_a_server_not_connected_continue_here_sent_once_or_not()
    {
        var late = At + TimeSpan.FromHours(1);
        var deskbarsOwn = Act(queued: At);
        var stop = Act(HostedActKind.Stop, queued: At);
        var sentOnce = Comment(At, sent: true);
        var queue = HostedActQueue.Empty.With(deskbarsOwn).With(stop).With(sentOnce);

        // The copy there is ended once it is back, so a comment it may have got goes here too.
        Assert.Equal(new[] { sentOnce }, queue.AwayTooLong(late, _ => false, _ => null));
        Assert.Empty(HostedActQueue.Empty.With(Comment(At)).AwayTooLong(late, _ => true, _ => null));
    }

    [Fact]
    public void Without_takes_the_handed_over_acts_out_and_keeps_the_rest()
    {
        var (one, two) = (Comment(At), Comment(At));
        var queue = HostedActQueue.Empty.With(one).With(two);

        Assert.Equal(new[] { two }, queue.Without([one.Act.Id]).Pending);
    }

    [Fact]
    public void The_continued_message_names_the_away_pc_the_task_and_carries_the_comments()
    {
        var message = SessionMove.ContinuedHereMessage(TaskId, "IT-PC094", "You commented: check the task");

        Assert.Contains("IT-PC094", message);
        Assert.Contains(TaskId.ToString(), message);
        Assert.EndsWith("You commented: check the task", message);
    }
}
