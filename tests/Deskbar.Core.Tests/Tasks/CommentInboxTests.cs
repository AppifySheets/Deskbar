using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The per-session inbox a comment is delivered into and a session's waiting Stop hook watches (CommentInbox; plan
// docs/superpowers/plans/2026-11-24-comment-wakes-session.md, Task 3). Each test has a scratch folder of its own.
public sealed class CommentInboxTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-inbox-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset clock = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    CommentInbox Inbox() => new(folder, () => clock);

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    [Fact]
    public void Register_writes_a_generation_newer_than_any_before()
    {
        var inbox = Inbox();

        var first = inbox.Register("s1").Value;
        var second = inbox.Register("s1").Value;

        Assert.True(second.Generation > first.Generation);
        Assert.Equal(second.Generation.ToString(), File.ReadAllText(second.GenPath).Trim());
        Assert.Equal(Path.Combine(folder, "s1.md"), second.InboxPath);
        Assert.False(File.Exists(second.InboxPath));
    }

    // Task 40820b17: the waiter's client asks a silent Deskbar again for up to a minute, so its ask can arrive after a
    // later Stop's waiter registered. Carrying when it first asked, it is refused then, and the newer waiter keeps the inbox.
    [Fact]
    public void A_late_ask_does_not_take_over_from_a_waiter_registered_after_it()
    {
        var inbox = Inbox();
        var askedAt = clock.ToUnixTimeMilliseconds();
        clock = clock.AddSeconds(20);
        var newer = inbox.Register("s1").Value;
        clock = clock.AddSeconds(20);

        var late = inbox.Register("s1", askedAt);

        Assert.True(late.IsFailure);
        Assert.Equal(newer.Generation.ToString(), File.ReadAllText(newer.GenPath).Trim());
    }

    // ...while an ask made after the last waiter registered (the usual case: the previous turn's waiter) goes ahead.
    [Fact]
    public void An_ask_made_after_the_last_waiter_registered_goes_ahead()
    {
        var inbox = Inbox();
        var previous = inbox.Register("s1").Value;
        clock = clock.AddSeconds(30);
        var askedAt = clock.ToUnixTimeMilliseconds();
        clock = clock.AddSeconds(5);

        var waiter = inbox.Register("s1", askedAt);

        Assert.True(waiter.IsSuccess);
        Assert.True(waiter.Value.Generation > previous.Generation);
    }

    [Fact]
    public void Two_deliveries_arrive_together()
    {
        var inbox = Inbox();
        var paths = inbox.Register("s1").Value;

        inbox.Deliver("s1", "first");
        inbox.Deliver("s1", "second");

        // Task 0a2ec478: the first carries the request to echo what woke the session, the second adds none.
        Assert.Equal($"first\n\n{WakeEcho.Request}\n\nsecond", File.ReadAllText(paths.InboxPath).Trim());
    }

    // Deskbar-reports #72: the same message delivered again before the session took the first (Reevaluate pressed three
    // times) waits there once, not three times in one wake; a different message, even one that is part of it, still joins.
    [Fact]
    public void The_same_message_waits_once()
    {
        var inbox = Inbox();
        var paths = inbox.Register("s1").Value;

        inbox.Deliver("s1", "Deskbar: reevaluate task 4f783e3e");
        inbox.Deliver("s1", "Deskbar: reevaluate task 4f783e3e");
        inbox.Deliver("s1", "Deskbar: reevaluate task 4f783e3e\n");
        inbox.Deliver("s1", "Deskbar");

        Assert.Equal($"Deskbar: reevaluate task 4f783e3e\n\n{WakeEcho.Request}\n\nDeskbar", File.ReadAllText(paths.InboxPath).Trim());
    }

    // The registration is the gen file itself, so a Deskbar restarted since (every merge releases one) still knows a
    // waiter is there, and when it lapses.
    [Fact]
    public void A_waiter_lapses_a_month_after_it_registered_even_across_a_restart()
    {
        Assert.True(Inbox().Lapsed("s1"));
        Inbox().Register("s1");

        clock = clock.AddDays(29);
        Assert.False(Inbox().Lapsed("s1"));

        clock = clock.AddDays(2);
        Assert.True(Inbox().Lapsed("s1"));
    }

    [Fact]
    public void Forget_deletes_both_files()
    {
        var inbox = Inbox();
        var paths = inbox.Register("s1").Value;
        inbox.Deliver("s1", "unread");

        inbox.Forget("s1");

        Assert.False(File.Exists(paths.InboxPath));
        Assert.False(File.Exists(paths.GenPath));
        Assert.True(inbox.Lapsed("s1"));
    }

    // A session id is used as a file name, so one that could climb out of the folder is refused.
    [Fact]
    public void A_session_id_that_is_not_a_plain_name_is_refused()
    {
        Assert.True(Inbox().Register(@"..\x").IsFailure);
        Assert.True(Inbox().Deliver("a/b", "x").IsFailure);
    }

    // Task daeaa26c: right before a resume the waiter is retired, so an orphan exits; a comment already waiting stays.
    [Fact]
    public void Retiring_ends_the_waiter_and_keeps_the_inbox()
    {
        Inbox().Register("s1");
        Inbox().Deliver("s1", "waiting comment");

        Inbox().Retire("s1");

        Assert.True(Inbox().Lapsed("s1"));
        Assert.False(File.Exists(Path.Combine(folder, "s1.gen")));
        Assert.Contains("waiting comment", File.ReadAllText(Path.Combine(folder, "s1.md")));
    }

    // Task c7626c04, review of the branch: a keep-warm round's message is never glued to real work in one wake.
    [Fact]
    public void A_message_arriving_drops_an_unread_keep_warm_round()
    {
        var round = SessionBriefing.KeepWarm(Guid.NewGuid());
        Inbox().Deliver("s1", round);

        Inbox().Deliver("s1", "a comment");

        Assert.Equal($"a comment\n\n{WakeEcho.Request}", File.ReadAllText(Path.Combine(folder, "s1.md")).Trim());
    }

    // Task 0a2ec478: the waiter's wake shows the user only the hook's label, so a message carries the request to say what
    // woke the session; a keep-warm round, answered with OK alone, never does.
    [Fact]
    public void A_keep_warm_round_carries_no_echo_request()
    {
        var round = SessionBriefing.KeepWarm(Guid.NewGuid());

        Inbox().Deliver("s1", round);

        Assert.Equal(round, File.ReadAllText(Path.Combine(folder, "s1.md")).Trim());
    }

    // ...a manager page message already carries the manager's own request, so it gets no second one...
    [Fact]
    public void A_page_message_keeps_the_managers_request_alone()
    {
        var page = ManagerSession.ByWaiter(ManagerSession.PageMessage("hello", CSharpFunctionalExtensions.Maybe<string>.None));

        Inbox().Deliver("s1", page);

        var stored = File.ReadAllText(Path.Combine(folder, "s1.md"));
        Assert.Contains(ManagerSession.EchoRequest, stored);
        Assert.DoesNotContain(WakeEcho.Request, stored);
    }

    // ...and a message taken for a resume becomes a prompt the terminal shows as the user's own line, so it goes without.
    [Fact]
    public void A_taken_message_loses_the_echo_request()
    {
        Inbox().Deliver("s1", "first");
        Inbox().Deliver("s1", "second");

        Assert.Equal("first\n\nsecond", Inbox().Take("s1").Value.Trim());
    }

    // Deskbar task 9bb5abef: comments put in the mid-turn file of a turn that then ended with no waiter registering were
    // stranded there, and the next comment, delivered to the inbox, woke the session alone. Delivered after the turn,
    // the stranded words go first and the new comment after them, in one wake, and the mid-turn file is gone.
    [Fact]
    public void A_delivery_after_the_turn_takes_the_stranded_mid_turn_words_first()
    {
        Inbox().DeliverNow("s1", "so?", clock);
        Inbox().DeliverNow("s1", "dude", clock);

        Assert.True(Inbox().DeliverAfterTurn("s1", "hey").IsSuccess);

        Assert.False(File.Exists(Path.Combine(folder, "s1.now.md")));
        Assert.Equal("so?\n\ndude\n\nhey", Inbox().Take("s1").Value.Trim());
    }

    // ...and with nothing stranded it is a plain delivery.
    [Fact]
    public void A_delivery_after_the_turn_with_nothing_stranded_is_a_plain_delivery()
    {
        Assert.True(Inbox().DeliverAfterTurn("s1", "hey").IsSuccess);

        Assert.Equal("hey", Inbox().Take("s1").Value.Trim());
    }

    // A mid-turn comment goes to the mail hook without the request (it is no wake); folded into the inbox at the turn's
    // end, it gets it, because the waiter hands it over then.
    [Fact]
    public void A_mid_turn_comment_gets_the_request_only_when_folded_for_the_waiter()
    {
        Inbox().DeliverNow("s1", "while working", clock);
        Assert.Equal("while working", File.ReadAllText(Path.Combine(folder, "s1.now.md")).Trim());

        clock = clock.AddSeconds(5);
        Inbox().Register("s1");

        Assert.Equal($"while working\n\n{WakeEcho.Request}", File.ReadAllText(Path.Combine(folder, "s1.md")).Trim());
    }

    [Fact]
    public void An_unread_round_is_taken_back_and_nothing_else_is()
    {
        Inbox().Deliver("s1", SessionBriefing.KeepWarm(Guid.NewGuid()));
        Inbox().Deliver("s2", "a comment");

        Assert.True(Inbox().TakeKeepWarm("s1"));
        Assert.False(Inbox().Waiting("s1"));
        Assert.False(Inbox().TakeKeepWarm("s2"));
        Assert.True(Inbox().Waiting("s2"));
    }

    [Fact]
    public void A_round_is_not_only_a_round_beside_the_keepers_resume_or_a_regenerate_request()
    {
        var round = SessionBriefing.KeepWarm(Guid.NewGuid());

        Assert.False(SessionBriefing.OnlyKeepWarm(round + "\n\n" + SessionKeeper.ContinueMessage));
        Assert.False(SessionBriefing.OnlyKeepWarm(round + "\n\n" + SessionBriefing.Regenerate(new TaskItem(Guid.NewGuid(), "t",
            CSharpFunctionalExtensions.Maybe<Guid>.None, Deskbar.Core.Tasks.TaskStatus.InProgress, "", CSharpFunctionalExtensions.Maybe<string>.None,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [], []))));
    }
}
