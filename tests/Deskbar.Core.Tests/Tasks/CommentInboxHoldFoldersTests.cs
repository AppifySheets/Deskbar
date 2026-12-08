using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The waiter scripts' answer folders, claude-inbox\hold-<n>-<n> (CommentInbox.SweepHoldFolders, task 46e9b000): a script
// killed before its own `rd` leaves one behind, and the app's minute sweep deletes it once no waiter can use it, but never
// the session's current waiter's, which a script waiting through a Deskbar restart still writes into.
public sealed class CommentInboxHoldFoldersTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-holdfolders-" + Guid.NewGuid().ToString("N"));

    CommentInbox Inbox() => new(folder, () => DateTimeOffset.UtcNow);

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    // An answer folder as the script and its client leave it: reply.txt with what the client wrote, words.txt empty,
    // both and the folder last changed `age` ago.
    string Answer(string name, string reply, TimeSpan age)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "reply.txt"), reply);
        File.WriteAllText(Path.Combine(path, "words.txt"), "");
        var at = DateTime.UtcNow - age;
        Directory.EnumerateFiles(path).ToList().ForEach(file => File.SetLastWriteTimeUtc(file, at));
        Directory.SetLastWriteTimeUtc(path, at);
        return path;
    }

    static readonly TimeSpan Old = TimeSpan.FromMinutes(10);

    [Fact]
    public void A_folder_of_a_waiter_a_later_turn_replaced_goes()
    {
        var first = Inbox().Register("s1").Value;
        var stale = Answer("hold-1-2", $"s1 {first.Generation}\r\n", Old);
        var second = Inbox().Register("s1").Value;
        var current = Answer("hold-3-4", $"s1 {second.Generation}\r\n", Old);

        var swept = Inbox().SweepHoldFolders();

        Assert.Equal([stale], swept);
        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(current));
    }

    [Fact]
    public void A_folder_of_a_retired_waiter_goes()
    {
        var waiter = Inbox().Register("s1").Value;
        var path = Answer("hold-1-2", $"s1 {waiter.Generation}\r\n", Old);
        Inbox().Retire("s1");

        Inbox().SweepHoldFolders();

        Assert.False(Directory.Exists(path));
    }

    // A script in its :back loop waits through Deskbar's restart, when the sweep runs first, and then writes into this same
    // folder again, however long its session has been idle.
    [Fact]
    public void The_current_waiters_folder_stays_however_old()
    {
        var waiter = Inbox().Register("s1").Value;
        var path = Answer("hold-1-2", $"s1 {waiter.Generation}\r\n", TimeSpan.FromDays(30));

        Assert.Empty(Inbox().SweepHoldFolders());
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void A_folder_changed_in_the_last_two_minutes_stays_even_when_stale()
    {
        Inbox().Register("s1");
        var path = Answer("hold-1-2", "s1 1\r\n", TimeSpan.FromSeconds(30));

        Assert.Empty(Inbox().SweepHoldFolders());
        Assert.True(Directory.Exists(path));
    }

    // Killed before its client registered, or refused by an older exe: no waiter to compare, so only age decides.
    [Fact]
    public void A_folder_that_names_no_waiter_goes_after_a_day()
    {
        var young = Answer("hold-1-2", "", TimeSpan.FromHours(5));
        var old = Answer("hold-3-4", "", TimeSpan.FromDays(2));

        Assert.Equal([old], Inbox().SweepHoldFolders());
        Assert.True(Directory.Exists(young));
    }

    // Only the script's own folders: a session's mail claims and anything else in the inbox folder are not its business.
    [Fact]
    public void Folders_not_named_as_the_script_names_them_stay()
    {
        var mail = Answer("s1.mail-1-2", "s1 1\r\n", TimeSpan.FromDays(2));
        var other = Answer("hold-me", "", TimeSpan.FromDays(2));

        Assert.Empty(Inbox().SweepHoldFolders());
        Assert.True(Directory.Exists(mail));
        Assert.True(Directory.Exists(other));
    }

    // A gen file that is there but does not read (Register rewriting it that instant) is not taken for a replaced waiter.
    [Fact]
    public void A_gen_file_that_does_not_read_keeps_the_folder()
    {
        var waiter = Inbox().Register("s1").Value;
        var path = Answer("hold-1-2", $"s1 {waiter.Generation - 5}\r\n", Old);
        File.WriteAllText(waiter.GenPath, "");

        Assert.Empty(Inbox().SweepHoldFolders());
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void No_inbox_folder_sweeps_nothing() =>
        Assert.Empty(Inbox().SweepHoldFolders());
}
