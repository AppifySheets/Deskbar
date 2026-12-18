using System.Text;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A comment waiter's hold inside its client (CommentInbox.Hold, task 10b92dfd): the old cmd loop's rules, now in C#, and the
// running Deskbar's mark the hold watches. Each test registers a waiter for real (so the gen file is what Deskbar writes)
// and holds it in a scratch folder.
[Trait("Category", "WindowsOnly")]
public sealed class CommentInboxHoldTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-hold-" + Guid.NewGuid().ToString("N"));

    CommentInbox Inbox() => new(folder, () => DateTimeOffset.UtcNow);

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    // A short tick for the tests that need the timer, and a long one for those that prove the watcher wakes the hold.
    static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);
    static readonly TimeSpan Long = TimeSpan.FromMinutes(1);

    static CancellationToken Within(TimeSpan limit) => new CancellationTokenSource(limit).Token;

    Task<CommentInbox.Held> Held(long generation, TimeSpan tick, Func<bool>? claudeRuns = null, Func<bool>? deskbarRuns = null,
        CancellationToken token = default) =>
        Inbox().Hold("s1", generation, claudeRuns ?? (() => true), deskbarRuns ?? (() => true), tick,
            token == default ? Within(TimeSpan.FromSeconds(20)) : token);

    [Fact]
    public async Task A_waiting_message_wakes_with_its_bytes_unchanged_and_leaves_nothing_behind()
    {
        var waiter = Inbox().Register("s1").Value;
        var words = Encoding.UTF8.GetBytes("Deskbar: the user commented\n\nგამარჯობა & <ok>\n");
        File.WriteAllBytes(waiter.InboxPath, words);

        var held = await Held(waiter.Generation, Short);

        Assert.Equal(CommentInbox.HoldEnd.Woke, held.End);
        Assert.Equal(words, held.Words);
        Assert.False(File.Exists(waiter.InboxPath));
        Assert.Empty(Directory.GetFiles(folder, "s1.md.*"));
    }

    // The watcher, not the tick, wakes it: the tick is a minute, and the message is handed over in seconds.
    [Fact]
    public async Task A_message_that_arrives_while_it_holds_wakes_it_without_waiting_for_the_tick()
    {
        var waiter = Inbox().Register("s1").Value;
        var hold = Held(waiter.Generation, Long);
        await Task.Delay(300);
        Assert.False(hold.IsCompleted);

        File.WriteAllText(waiter.InboxPath, "later comment\n");
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CommentInbox.HoldEnd.Woke, held.End);
        Assert.Equal("later comment\n", Encoding.UTF8.GetString(held.Words));
    }

    // A later turn's waiter registered: this one ends and leaves the message to it.
    [Fact]
    public async Task A_newer_waiter_ends_it_and_keeps_the_message()
    {
        var inbox = Inbox();
        var old = inbox.Register("s1").Value;
        await Task.Delay(5);
        inbox.Register("s1");
        File.WriteAllText(old.InboxPath, "for the newer waiter\n");

        var held = await Held(old.Generation, Short);

        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
        // The end names its look, for the client's trace line (Deskbar task 9beb03dc).
        Assert.StartsWith("the session's gen file", held.Why);
        Assert.True(File.Exists(old.InboxPath));
    }

    // The hold reads the gen file SHARED (review of the branch): registrations writing it while a hold looks as fast as it
    // can all go through.
    [Fact]
    public async Task Registrations_while_it_holds_all_write_the_gen_file()
    {
        var inbox = Inbox();
        var old = inbox.Register("s1").Value;
        var hold = Held(old.Generation, TimeSpan.FromMilliseconds(1));

        var registered = Enumerable.Range(0, 200).Select(_ => inbox.Register("s1")).ToList();
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(registered, r => Assert.True(r.IsSuccess));
        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
    }

    // The session ended (its gen file gone) while it held: it ends and leaves the message.
    [Fact]
    public async Task A_forgotten_session_ends_it_through_the_watcher()
    {
        var waiter = Inbox().Register("s1").Value;
        var hold = Held(waiter.Generation, Long);
        await Task.Delay(300);

        File.Delete(waiter.GenPath);
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
    }

    // The session's Claude process went (task adccefa9): it ends, and a message still to come stays for the next waiter.
    [Fact]
    public async Task Its_Claude_process_gone_ends_it()
    {
        var waiter = Inbox().Register("s1").Value;
        var runs = true;
        var hold = Held(waiter.Generation, Short, claudeRuns: () => runs);
        await Task.Delay(200);
        Assert.False(hold.IsCompleted);

        runs = false;
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
        Assert.StartsWith("the session's Claude process", held.Why);
    }

    // A message already there is handed over even when the Claude process, or Deskbar, has just gone: the claim comes first.
    [Fact]
    public async Task A_waiting_message_is_handed_over_before_anything_gone_ends_it()
    {
        var waiter = Inbox().Register("s1").Value;
        File.WriteAllText(waiter.InboxPath, "last words\n");

        var held = await Held(waiter.Generation, Short, claudeRuns: () => false, deskbarRuns: () => false);

        Assert.Equal(CommentInbox.HoldEnd.Woke, held.End);
    }

    // Deskbar went (an update, a Debug build stopped to be rebuilt): the client steps aside, and the registration stays for
    // the restart.
    [Fact]
    public async Task Deskbar_gone_sends_it_away_and_leaves_the_registration()
    {
        var waiter = Inbox().Register("s1").Value;
        var up = true;
        var hold = Held(waiter.Generation, Short, deskbarRuns: () => up);
        await Task.Delay(200);
        Assert.False(hold.IsCompleted);

        up = false;
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CommentInbox.HoldEnd.Away, held.End);
        Assert.Equal(waiter.Generation.ToString(), File.ReadAllText(waiter.GenPath).Trim());
    }

    // An empty inbox is nothing to wake a session for: it is taken away and the hold goes on.
    [Fact]
    public async Task An_empty_message_does_not_wake_it()
    {
        var waiter = Inbox().Register("s1").Value;
        File.WriteAllText(waiter.InboxPath, "");

        var held = await Held(waiter.Generation, Short, token: Within(TimeSpan.FromMilliseconds(500)));

        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
        Assert.False(File.Exists(waiter.InboxPath));
    }

    [Fact]
    public async Task A_session_id_that_names_no_file_ends_it_at_once()
    {
        var held = await Inbox().Hold("..\\s1", 1, () => true, () => true, Long, Within(TimeSpan.FromSeconds(5)));

        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
    }

    // The running mark (CommentInbox.DeskbarMarkName): the clients read it, and a writer is kept out while it is held,
    // which is how the waiter script tells that Deskbar is back.
    [Fact]
    public async Task The_running_mark_names_Deskbar_and_keeps_writers_out_while_it_is_held()
    {
        var inbox = Inbox();
        var mark = await inbox.MarkRunning(new ClaudeProcess(1234, 5678), _ => { }, Within(TimeSpan.FromSeconds(5)));
        var path = Path.Combine(folder, CommentInbox.DeskbarMarkName);

        Assert.Equal(new ClaudeProcess(1234, 5678), inbox.RunningDeskbar().Value);
        Assert.Throws<IOException>(() => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite).Dispose());

        mark.Dispose();
        new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite).Dispose();
        Assert.Equal(new ClaudeProcess(1234, 5678), inbox.RunningDeskbar().Value);
    }

    // A Deskbar starting while the copy before it, or a waiter script's append, holds the mark waits its turn, however
    // long that takes (second review of the branch), and says so now and then.
    //
    // It waits for the trace line itself, not for a fixed time. MarkRunning traces every tenth failed try, about 4.5 s
    // in on an idle machine; the test used to wait 7 s and then expect the line, and on a loaded CI runner, where each
    // retry's continuation queues for a thread, ten tries did not fit. The assertion failed, the mark opened a moment
    // later with nobody to close it, and Dispose could not delete the folder ("deskbar.running ... being used by another
    // process"), which hid the real failure behind a second one. Now the mark is closed in the finally whatever happens.
    [Fact]
    public async Task Marking_waits_for_whoever_holds_the_mark()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, CommentInbox.DeskbarMarkName);
        var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var traced = new List<string>();
        bool Traced() { lock (traced) return traced.Count > 0; }
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var marking = Inbox().MarkRunning(new ClaudeProcess(1, 2), line => { lock (traced) traced.Add(line); }, stop.Token);
        try
        {
            // An async poll rather than SpinWait.SpinUntil, which would block a thread-pool thread and slow the very
            // retries it is waiting for.
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!Traced() && waited.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(50);
            Assert.True(Traced(), "MarkRunning never said it was still waiting for the mark");
            Assert.False(marking.IsCompleted);

            writer.Dispose();
            await marking.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            // Whatever failed above: release the writer, stop the retries, and close a mark that did open, so Dispose
            // can delete the folder and the first failure is the one reported.
            writer.Dispose();
            stop.Cancel();
            await marking.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
        }
    }

    // A claim of this generation left behind (its client killed before the words were out) is handed over before the
    // inbox is claimed over it, and the inbox waits for the next waiter (second review of the branch).
    [Fact]
    public async Task A_claim_left_behind_is_handed_over_before_the_inbox_is_claimed_over_it()
    {
        var waiter = Inbox().Register("s1").Value;
        File.WriteAllText($"{waiter.InboxPath}.{waiter.Generation}", "claimed before the restart\n");
        File.WriteAllText(waiter.InboxPath, "arrived since\n");

        var held = await Held(waiter.Generation, Short);

        Assert.Equal("claimed before the restart\n", Encoding.UTF8.GetString(held.Words));
        Assert.Equal("arrived since\n", File.ReadAllText(waiter.InboxPath));
    }

    // Words a client could not write go back as the inbox, unless a newer message is there.
    [Fact]
    public void Words_put_back_become_the_inbox_unless_a_newer_one_is_there()
    {
        var inbox = Inbox();
        var waiter = inbox.Register("s1").Value;

        Assert.True(inbox.PutBack("s1", Encoding.UTF8.GetBytes("put back\n")));
        Assert.Equal("put back\n", File.ReadAllText(waiter.InboxPath));
        Assert.False(inbox.PutBack("s1", Encoding.UTF8.GetBytes("second\n")));
        Assert.Equal("put back\n", File.ReadAllText(waiter.InboxPath));
    }

    // ---- a session leaving for another machine once its turn ends (Deskbar-reports #140, CommentInbox.Leaving.cs) ----

    // The report's race: the session's turn ended with a comment in its inbox, and its waiter woke it on the server before
    // the move could begin. Marked as leaving, the waiter leaves the inbox for the move.
    [Fact]
    public async Task A_session_marked_as_leaving_is_not_woken_and_its_inbox_stays()
    {
        var inbox = Inbox();
        var waiter = inbox.Register("s1").Value;
        inbox.MarkLeaving("s1");
        File.WriteAllText(waiter.InboxPath, "and build it\n");

        var hold = Held(waiter.Generation, Short);
        await Task.Delay(400);

        Assert.False(hold.IsCompleted);
        Assert.Equal("and build it\n", File.ReadAllText(waiter.InboxPath));
        Assert.True(inbox.HeldForMove("s1", waiter.Generation));
    }

    // The leave act ends the session, and its Claude process going ends the hold as it always did.
    [Fact]
    public async Task A_held_waiter_still_ends_when_its_claude_process_goes()
    {
        var inbox = Inbox();
        var waiter = inbox.Register("s1").Value;
        inbox.MarkLeaving("s1");
        File.WriteAllText(waiter.InboxPath, "unread\n");
        var runs = true;

        var hold = Held(waiter.Generation, Short, claudeRuns: () => runs);
        await Task.Delay(200);
        runs = false;
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CommentInbox.HoldEnd.Ended, held.End);
        Assert.True(File.Exists(waiter.InboxPath));
    }

    // The mark gone (the move is off, or Forget), the waiter hands the inbox over at its next look.
    [Fact]
    public async Task Once_the_mark_goes_the_waiter_hands_the_inbox_over()
    {
        var inbox = Inbox();
        var waiter = inbox.Register("s1").Value;
        inbox.MarkLeaving("s1");
        File.WriteAllText(waiter.InboxPath, "now\n");
        var hold = Held(waiter.Generation, Short);
        await Task.Delay(200);

        inbox.Unmark("s1");
        var held = await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CommentInbox.HoldEnd.Woke, held.End);
        Assert.Equal("now\n", Encoding.UTF8.GetString(held.Words));
    }

    // Bounded twice: LeaveGrace from the later of the mark and the waiter's registration, and LeavingLasts from the mark.
    [Fact]
    public void The_hold_lapses_after_the_grace_and_an_old_mark_holds_nothing()
    {
        const long mark = 1_000_000_000_000;
        var grace = (long)CommentInbox.LeaveGrace.TotalMilliseconds;
        var lasts = (long)CommentInbox.LeavingLasts.TotalMilliseconds;

        // The Stop's waiter registers after the queue: held from its registration.
        Assert.True(CommentInbox.HoldsBack(mark, mark + 60_000, mark + 60_000 + grace - 1));
        Assert.False(CommentInbox.HoldsBack(mark, mark + 60_000, mark + 60_000 + grace));
        // A waiter from before the queue: held from the mark.
        Assert.True(CommentInbox.HoldsBack(mark, mark - 60_000, mark + grace - 1));
        Assert.False(CommentInbox.HoldsBack(mark, mark - 60_000, mark + grace));
        // A waiter registered long after an old mark holds back no more.
        Assert.False(CommentInbox.HoldsBack(mark, mark + lasts, mark + lasts + 1));
    }

    // A session with no mark is never held, and Forget takes the mark with the rest.
    [Fact]
    public void No_mark_holds_nothing_and_forget_takes_the_mark()
    {
        var inbox = Inbox();
        var waiter = inbox.Register("s1").Value;
        Assert.False(inbox.HeldForMove("s1", waiter.Generation));

        inbox.MarkLeaving("s1");
        inbox.Forget("s1");

        Assert.False(inbox.HeldForMove("s1", waiter.Generation));
        Assert.Empty(Directory.GetFiles(folder, "s1.leaving"));
    }

    // The leave sends a COPY of the unread words (review of the fix): the mid-turn file is folded in, nothing is deleted, so
    // a move that fails after the leave leaves them for a resume on this machine.
    [Fact]
    public void The_unread_copy_folds_the_mid_turn_words_in_and_deletes_nothing()
    {
        var inbox = Inbox();
        var waiter = inbox.Register("s1").Value;
        File.WriteAllText(waiter.InboxPath, "first\n");
        File.WriteAllText(Path.Combine(folder, "s1.now.md"), "second\n");

        var copy = inbox.UnreadCopy("s1");

        Assert.True(copy.HasValue);
        Assert.Contains("first", copy.Value);
        Assert.Contains("second", copy.Value);
        Assert.True(copy.Value.IndexOf("first", StringComparison.Ordinal) < copy.Value.IndexOf("second", StringComparison.Ordinal));
        Assert.Contains("second", File.ReadAllText(waiter.InboxPath));
        Assert.False(inbox.UnreadCopy("s2").HasValue);
    }
}
