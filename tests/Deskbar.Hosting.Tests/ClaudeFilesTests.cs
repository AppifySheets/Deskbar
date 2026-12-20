namespace Deskbar.Hosting.Tests;

// Replacing Claude Code's files while something reads them (ClaudeFiles, Deskbar task 876c2b47). The account switch failed
// with "Access to the path is denied" because File.Move over a file another process holds open is refused on Windows.
// Each test works in its own temp folder.
public sealed class ClaudeFilesTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("deskbar-claude-files-").FullName;
    string Target => Path.Combine(dir, ".credentials.json");

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Fact]
    public void A_file_a_reader_holds_open_with_delete_sharing_is_replaced()
    {
        File.WriteAllText(Target, "old");
        // How Node, so Claude Code, opens a file it reads: every share flag.
        using (var reader = new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            ClaudeFiles.Replace(Target, "new");

        Assert.Equal("new", File.ReadAllText(Target));
        Assert.Single(Directory.GetFiles(dir));
    }

    [Fact]
    public void A_file_held_while_read_by_Read_is_replaced()
    {
        File.WriteAllText(Target, "old");
        using (var reader = new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal("old", ClaudeFiles.Read(Target));
        ClaudeFiles.Replace(Target, "new");

        Assert.Equal("new", ClaudeFiles.Read(Target));
    }

    [Fact]
    public async Task A_hold_that_ends_within_the_retries_is_waited_out()
    {
        File.WriteAllText(Target, "old");
        // Read sharing only, which even a POSIX rename is refused under: only the retry gets past it.
        var reader = new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Delay(200).ContinueWith(_ => reader.Dispose());

        ClaudeFiles.Replace(Target, "new");
        await release;

        Assert.Equal("new", File.ReadAllText(Target));
    }

    [Fact]
    public void A_missing_file_reads_as_null() => Assert.Null(ClaudeFiles.Read(Target));
}
