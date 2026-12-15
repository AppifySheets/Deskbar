using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests;

// Deskbar task 2a40fdf5: the hosting PC looks again after handing a comment to an idle session's inbox, and restarts the
// session when the waiter it trusted never claimed it (InboxPickup.Missed). These pin when it may and may not.
public sealed class InboxPickupTests
{
    static readonly Maybe<long> Gen = 1797190028300L;

    // An idle background session with a process and a short id: the list's row after its turn ended ("idle", state "done").
    static Maybe<ClaudeAgent> Idle(Func<ClaudeAgent, ClaudeAgent>? change = null)
    {
        var agent = new ClaudeAgent("s1", Maybe.From("2365a452"), @"D:\repo", Background: true, Busy: false, Name: "task") { State = "done" };
        return change is null ? agent : change(agent);
    }

    // The 2026-12-13 case: two comments in the inbox, the gen file unchanged since the hand-over, the session idle.
    [Fact]
    public void An_unclaimed_inbox_under_the_same_waiter_of_an_idle_session_was_missed() =>
        Assert.True(InboxPickup.Missed(unread: true, Gen, Gen, Idle()));

    [Fact]
    public void A_claimed_inbox_was_not_missed() =>
        Assert.False(InboxPickup.Missed(unread: false, Gen, Gen, Idle()));

    // A turn ran and ended since: its Stop registered a newer waiter, which reads whatever is in the inbox now.
    [Fact]
    public void A_newer_waiter_since_the_hand_over_takes_it() =>
        Assert.False(InboxPickup.Missed(unread: true, Gen, Maybe.From(Gen.Value + 1), Idle()));

    // Retired meanwhile (a stop or resume of this server's own): that road has dealt with the inbox.
    [Fact]
    public void A_retired_waiter_is_not_second_guessed() =>
        Assert.False(InboxPickup.Missed(unread: true, Gen, Maybe<long>.None, Idle()));

    // In a turn (the waiter woke it, or the user typed): the inbox is read at that turn's Stop.
    [Fact]
    public void A_session_in_a_turn_is_left_to_its_stop() =>
        Assert.False(InboxPickup.Missed(unread: true, Gen, Gen, Idle(a => a with { Busy = true, State = Maybe.From("working") })));

    // Its turn over while a job of its own runs on (busy/done) is idle all the same.
    [Fact]
    public void A_session_whose_own_job_runs_after_its_turn_is_idle() =>
        Assert.True(InboxPickup.Missed(unread: true, Gen, Gen, Idle(a => a with { Busy = true })));

    // Never stopped: a dialog would be thrown away, a terminal window cannot be restarted, nor a row with no short id or
    // no process, nor one that is not listed at all.
    [Fact]
    public void Nothing_Deskbar_must_not_or_cannot_stop_is_missed()
    {
        Assert.False(InboxPickup.Missed(unread: true, Gen, Gen, Idle(a => a with { Waiting = true })));
        Assert.False(InboxPickup.Missed(unread: true, Gen, Gen, Idle(a => a with { Background = false })));
        Assert.False(InboxPickup.Missed(unread: true, Gen, Gen, Idle(a => a with { ShortId = Maybe<string>.None })));
        Assert.False(InboxPickup.Missed(unread: true, Gen, Gen, Idle(a => a with { HasProcess = false })));
        Assert.False(InboxPickup.Missed(unread: true, Gen, Gen, Maybe<ClaudeAgent>.None));
    }

    // CommentInbox's two readers the check uses: the inbox file alone (not the mid-turn file), and the gen file's number.
    [Fact]
    public void The_inbox_says_what_is_unread_and_which_waiter_is_on_the_books()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-pickup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var inbox = new CommentInbox(folder, () => DateTimeOffset.UtcNow);
            Assert.False(inbox.Unread("s1"));
            Assert.True(inbox.Generation("s1").HasNoValue);

            var registered = inbox.Register("s1").Value.Generation;
            inbox.Deliver("s1", "why draft?");

            Assert.True(inbox.Unread("s1"));
            Assert.Equal(registered, inbox.Generation("s1").Value);

            inbox.Retire("s1");
            Assert.True(inbox.Generation("s1").HasNoValue);
            Assert.True(inbox.Unread("s1"));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    // ---- the manager's tick (Deskbar task 348947a6): Watch keeps the first sighting, Overdue says it stood Within ----

    static readonly DateTimeOffset T0 = new(2026, 12, 15, 2, 40, 12, TimeSpan.Zero);
    static readonly Maybe<DateTime> W0 = new DateTime(2026, 12, 15, 2, 40, 12, DateTimeKind.Utc);

    // Claimed by a live waiter and refilled by a later wake between two looks, before that turn's Stop registered a newer
    // generation (review of the branch): the new write starts the clock again, so a healthy session is not stopped.
    [Fact]
    public void A_refilled_inbox_starts_the_watch_again()
    {
        var first = InboxPickup.Watch(Maybe<InboxPickup.Sighting>.None, unread: true, Gen, W0, Idle(), T0);
        var later = InboxPickup.Watch(first, unread: true, Gen, Maybe.From(W0.Value.AddSeconds(15)), Idle(), T0 + InboxPickup.Within);

        Assert.Equal(T0 + InboxPickup.Within, later.Value.At);
        Assert.False(InboxPickup.Overdue(later, T0 + InboxPickup.Within));
    }

    // The 2026-12-15 manager: a thrashing autocompact ended its turn with no Stop, its wake sat unread under the old waiter's
    // generation while the list read it idle. Two looks Within apart make it overdue.
    [Fact]
    public void An_inbox_unclaimed_under_one_waiter_for_Within_is_overdue()
    {
        var first = InboxPickup.Watch(Maybe<InboxPickup.Sighting>.None, unread: true, Gen, W0, Idle(), T0);
        var later = InboxPickup.Watch(first, unread: true, Gen, W0, Idle(), T0 + InboxPickup.Within);

        Assert.Equal(T0, later.Value.At);
        Assert.False(InboxPickup.Overdue(first, T0 + InboxPickup.Within - TimeSpan.FromSeconds(1)));
        Assert.True(InboxPickup.Overdue(later, T0 + InboxPickup.Within));
    }

    // A turn that ran and ended between the looks registered a newer waiter: the clock starts again from that one.
    [Fact]
    public void A_newer_waiter_starts_the_watch_again()
    {
        var first = InboxPickup.Watch(Maybe<InboxPickup.Sighting>.None, unread: true, Gen, W0, Idle(), T0);
        var later = InboxPickup.Watch(first, unread: true, Maybe.From(Gen.Value + 1), W0, Idle(), T0 + InboxPickup.Within);

        Assert.Equal(T0 + InboxPickup.Within, later.Value.At);
        Assert.False(InboxPickup.Overdue(later, T0 + InboxPickup.Within));
    }

    // Claimed, retired, or the manager in a turn now: nothing is watched, and a later sighting starts from scratch.
    [Fact]
    public void A_claimed_inbox_a_retired_waiter_or_a_busy_session_clears_the_watch()
    {
        var first = InboxPickup.Watch(Maybe<InboxPickup.Sighting>.None, unread: true, Gen, W0, Idle(), T0);
        var at = T0 + InboxPickup.Within;

        Assert.True(InboxPickup.Watch(first, unread: false, Gen, W0, Idle(), at).HasNoValue);
        Assert.True(InboxPickup.Watch(first, unread: true, Maybe<long>.None, W0, Idle(), at).HasNoValue);
        Assert.True(InboxPickup.Watch(first, unread: true, Gen, W0, Idle(a => a with { Busy = true, State = Maybe.From("working") }), at).HasNoValue);
        Assert.False(InboxPickup.Overdue(Maybe<InboxPickup.Sighting>.None, at));
    }
}
