using System.IO;
using System.Text;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Deskbar.Hosting.Control;
using Deskbar.Windows.Control;
using Deskbar.Windows.Monitoring;

namespace Deskbar.Windows.Tests;

// The client's half of a comment waiter's hold (WaiterHold, task 10b92dfd): which calls it takes, and what it prints and
// returns for the script (ClaudeSkill.WaitScript). The registration is a seam here, so no pipe and no Deskbar is needed;
// the inbox is a scratch folder registered for real through CommentInbox.
public sealed class WaiterHoldTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("deskbar-waiter-hold-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(50);

    [Theory]
    [InlineData("windows")]
    [InlineData("claude-wait", "--inbox", "C:\\box")]
    [InlineData("claude-hold", "--entry", "cli")]
    [InlineData("claude-hold", "--inbox")]
    public void Anything_but_a_claude_hold_with_its_folder_runs_as_before(params string[] args) =>
        Assert.True(WaiterHold.Wants(args).HasNoValue);

    // The codes sit above every code a reply carries, so a reply passed through can never wake a session.
    [Fact]
    public void Its_exit_codes_are_none_a_reply_carries() =>
        Assert.All([WaiterHold.Woke, WaiterHold.Away], code => Assert.DoesNotContain(code,
            new[] { ControlReply.Ok, ControlReply.Failed, ControlReply.NotRunning, ControlReply.NothingMatched }));

    [Fact]
    public void A_hold_registers_as_a_claude_wait_with_its_own_options_taken_out()
    {
        var request = WaiterHold.Wants(["claude-hold", "--inbox", "C:\\Deskbar\\claude-inbox", "--entry", "cli", "--from", "E:\\repo"]).Value;

        Assert.Equal("C:\\Deskbar\\claude-inbox", request.Folder);
        Assert.True(request.Held.HasNoValue);
        Assert.Equal(["claude-wait", "--entry", "cli", "--from", "E:\\repo"], request.Rest);
    }

    [Fact]
    public void A_held_waiter_names_its_session_and_generation()
    {
        var request = WaiterHold.Wants(["claude-hold", "--inbox", "C:\\box", "--entry", "cli", "--held", "s1", "123"]).Value;

        Assert.Equal(("s1", 123L), request.Held.Value);
        Assert.Equal(["claude-wait", "--entry", "cli"], request.Rest);
    }

    // What the script would read, and the exit code, for one run against the scratch inbox. stdout carries the waiter
    // from the start of the wait, whatever its end.
    (int ExitCode, string Stdout, byte[] Stderr, IReadOnlyList<string>? Sent) Ran(IReadOnlyList<string> args, ControlReply answer,
        Func<bool>? claudeRuns = null, Func<bool>? deskbarRuns = null)
    {
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        IReadOnlyList<string>? sent = null;
        var code = WaiterHold.Run(WaiterHold.Wants(args).Value,
            rest => { sent = rest; return answer; },
            () => new Kept(stdout), () => new Kept(stderr),
            new ProcessTree(), claudeRuns ?? (() => true), deskbarRuns ?? (() => true), Tick);
        return (code, Encoding.ASCII.GetString(stdout.ToArray()), stderr.ToArray(), sent);
    }

    string[] Hold(params string[] more) => ["claude-hold", "--inbox", folder, "--entry", "cli", .. more];

    [Fact]
    public void A_registered_waiter_hands_the_message_over_on_stderr()
    {
        var waiter = new CommentInbox(folder, () => DateTimeOffset.UtcNow).Register("s1").Value;
        var words = Encoding.UTF8.GetBytes("Deskbar: the user commented\n\nგამარჯობა\n");
        File.WriteAllBytes(waiter.InboxPath, words);

        var (code, stdout, stderr, sent) = Ran(Hold(), new ControlReply(ControlReply.Ok, $"s1 {waiter.Generation}\n"));

        Assert.Equal(WaiterHold.Woke, code);
        Assert.Equal(words, stderr);
        Assert.Equal($"s1 {waiter.Generation}\n", stdout);
        Assert.Equal(["claude-wait", "--entry", "cli"], sent);
    }

    // Deskbar not running for the whole minute, a refusal, an answer that does not read: a quiet 0.
    [Theory]
    [InlineData(ControlReply.NotRunning, "Deskbar is not running")]
    [InlineData(ControlReply.Failed, "refused")]
    [InlineData(ControlReply.Ok, "")]
    [InlineData(ControlReply.Ok, "not an answer")]
    public void Anything_but_a_registration_ends_quietly_with_0(int exitCode, string output)
    {
        var (code, stdout, stderr, _) = Ran(Hold(), new ControlReply(exitCode, output));

        Assert.Equal(0, code);
        Assert.Empty(stdout);
        Assert.Empty(stderr);
    }

    [Fact]
    public void A_held_waiter_asks_Deskbar_nothing()
    {
        var waiter = new CommentInbox(folder, () => DateTimeOffset.UtcNow).Register("s1").Value;
        File.WriteAllText(waiter.InboxPath, "after the restart\n");

        var (code, _, stderr, sent) = Ran(Hold("--held", "s1", waiter.Generation.ToString()), new ControlReply(ControlReply.NotRunning, ""));

        Assert.Equal(WaiterHold.Woke, code);
        Assert.Equal("after the restart\n", Encoding.UTF8.GetString(stderr));
        Assert.Null(sent);
    }

    [Fact]
    public void Deskbar_gone_prints_the_waiter_for_the_restart()
    {
        var waiter = new CommentInbox(folder, () => DateTimeOffset.UtcNow).Register("s1").Value;

        var (code, stdout, stderr, _) = Ran(Hold(), new ControlReply(ControlReply.Ok, $"s1 {waiter.Generation}"), deskbarRuns: () => false);

        Assert.Equal(WaiterHold.Away, code);
        Assert.Equal($"s1 {waiter.Generation}\n", stdout);
        Assert.Empty(stderr);
    }

    // The real check, left to WaiterHold: a mark naming a process that is not running sends the waiter away, and one
    // naming this very process keeps it.
    [Fact]
    public void The_running_mark_decides_whether_Deskbar_is_there()
    {
        var inbox = new CommentInbox(folder, () => DateTimeOffset.UtcNow);
        var waiter = inbox.Register("s1").Value;
        File.WriteAllText(Path.Combine(folder, CommentInbox.DeskbarMarkName), "999999:1");

        using var stdout = new MemoryStream();
        var code = WaiterHold.Run(WaiterHold.Wants(Hold("--held", "s1", waiter.Generation.ToString())).Value,
            _ => throw new InvalidOperationException("a held waiter registers nothing"),
            () => new Kept(stdout), () => new Kept(new MemoryStream()), new ProcessTree(), claudeRuns: () => true, tick: Tick);

        Assert.Equal(WaiterHold.Away, code);
    }

    [Fact]
    public void Its_Claude_process_gone_ends_it_quietly()
    {
        var waiter = new CommentInbox(folder, () => DateTimeOffset.UtcNow).Register("s1").Value;

        var (code, stdout, stderr, _) = Ran(Hold(), new ControlReply(ControlReply.Ok, $"s1 {waiter.Generation}"), claudeRuns: () => false);

        Assert.Equal(0, code);
        Assert.Equal($"s1 {waiter.Generation}\n", stdout);
        Assert.Empty(stderr);
    }

    // Words that cannot be written are put back as the inbox, and the session is not woken with nothing.
    [Fact]
    public void Words_that_cannot_be_written_go_back_to_the_inbox()
    {
        var waiter = new CommentInbox(folder, () => DateTimeOffset.UtcNow).Register("s1").Value;
        File.WriteAllText(waiter.InboxPath, "keep me\n");

        var code = WaiterHold.Run(WaiterHold.Wants(Hold()).Value, _ => new ControlReply(ControlReply.Ok, $"s1 {waiter.Generation}"),
            () => new MemoryStream(), () => throw new IOException("the pipe is broken"), new ProcessTree(), () => true, () => true, Tick);

        Assert.Equal(0, code);
        Assert.Equal("keep me\n", File.ReadAllText(waiter.InboxPath));
    }

    // The client disposes the stream it writes to; the test reads it afterwards.
    sealed class Kept(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
