using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A start or resume whose message would not fit on a Windows command line hands the message over in a file (Deskbar-reports
// #178); anything that fits, and any call that is not a session's, goes through untouched.
public sealed class LongMessageCliTests : IDisposable
{
    const string Session = "e6cf0f48-90ea-43b8-a52c-dc395b6072a4";
    const int WindowsLimit = 32_767;

    readonly string state = Directory.CreateTempSubdirectory("deskbar-long-message").FullName;
    readonly RecordingCli inner = new();

    public void Dispose() => Directory.Delete(state, recursive: true);

    sealed class RecordingCli : IClaudeCli
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
        {
            Calls.Add(arguments);
            return Task.FromResult(Result.Success("started"));
        }
    }

    string Files => Path.Combine(state, TaskImages.Folder, LongMessageCli.Folder);

    Task<Result<string>> Run(params string[] arguments) =>
        new LongMessageCli(inner, state).Run(arguments, @"C:\repo", TimeSpan.FromSeconds(30));

    // The report's case: a move with the most unread words a leave sends, on the arguments a server really runs.
    [Fact]
    public async Task A_moved_sessions_resume_with_64K_unread_fits_and_loses_no_word()
    {
        var task = Guid.NewGuid();
        var message = SessionMove.ResumeWithUnread(SessionMove.ResumeMessage(task, "IT-PC094", "this PC"), task, "IT-PC094",
            new string('"', SessionMove.UnreadLimit));

        var answer = await Run([.. SessionMove.ResumeArguments(Session, message, "opus")]);

        Assert.True(answer.IsSuccess);
        var sent = Assert.Single(inner.Calls);
        Assert.InRange(LongMessageCli.LengthOf(sent), 1, LongMessageCli.Budget);
        Assert.True(LongMessageCli.Budget < WindowsLimit);
        var file = Assert.Single(Directory.GetFiles(Files));
        Assert.Equal(message, File.ReadAllText(file));
        Assert.Contains(file, sent[^1]);
        // Both ends stay: the opening the hooks know the message by, and the closing line that names the task.
        Assert.StartsWith("Deskbar moved this session from IT-PC094", sent[^1]);
        Assert.EndsWith(SessionKeeper.TaskLine(task), sent[^1]);
        Assert.Equal(["--resume", Session], sent.SkipLast(1).TakeLast(2));
    }

    [Fact]
    public async Task A_message_that_fits_goes_as_it_is()
    {
        string[] arguments = ["--bg", "--resume", Session, new string('x', 20_000)];
        await Run(arguments);
        Assert.Equal(arguments, Assert.Single(inner.Calls));
        Assert.False(Directory.Exists(Files));
    }

    // Quotes and backslashes are escaped on the command line, so a shorter message full of them can still be too long.
    [Fact]
    public async Task Escaped_characters_count()
    {
        await Run("--bg", "--resume", Session, new string('"', 20_000));
        Assert.Contains("Read the whole message in", Assert.Single(inner.Calls)[^1]);
    }

    [Fact]
    public async Task A_one_shot_call_which_cannot_read_a_file_is_left_alone()
    {
        string[] arguments = ["-p", "--model", "sonnet", new string('x', 40_000)];
        await Run(arguments);
        Assert.Equal(arguments, Assert.Single(inner.Calls));
    }

    [Fact]
    public async Task The_same_message_twice_is_one_file()
    {
        var message = new string('x', 40_000);
        await Run("--bg", "--resume", Session, message);
        await Run("--bg", "--resume", Session, message);
        Assert.Single(Directory.GetFiles(Files));
    }

    [Fact]
    public async Task Old_files_go_when_a_new_one_is_written()
    {
        Directory.CreateDirectory(Files);
        var old = Path.Combine(Files, "old.md");
        var recent = Path.Combine(Files, "recent.md");
        File.WriteAllText(old, "old");
        File.WriteAllText(recent, "recent");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - LongMessageCli.KeptFor - TimeSpan.FromDays(1));

        await Run("--bg", new string('x', 40_000));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    // Sent cut, the words left out would be lost with nobody told.
    [Fact]
    public async Task A_message_that_cannot_be_saved_is_not_sent()
    {
        File.WriteAllText(Path.Combine(state, TaskImages.Folder), "a file where the folder should be");
        var answer = await Run("--bg", "--resume", Session, new string('x', 40_000));
        Assert.True(answer.IsFailure);
        Assert.Contains("could not be saved to a file", answer.Error);
        Assert.Empty(inner.Calls);
    }

    [Fact]
    public void A_cut_never_splits_an_emoji()
    {
        // Both cuts fall inside a pair: the head's after an odd start, the tail's before an odd end.
        var pairs = string.Concat(Enumerable.Repeat("\U0001F600", 10_000));
        var text = LongMessageCli.Shortened("x" + pairs + "x", "file.md");
        Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(text)));
    }
}
