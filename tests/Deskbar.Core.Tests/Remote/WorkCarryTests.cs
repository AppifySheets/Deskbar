using System.Diagnostics;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// A move carries its work (Deskbar task 203b7362, WorkCarry): packed in one clone, applied in another of the same origin,
// with real git in a temporary folder, since what matters is what git does with the bundle, the diff and the refs.
public sealed class WorkCarryTests : IDisposable
{
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-carry-test-" + Guid.NewGuid().ToString("N"));
    readonly ProcessGit git = new();

    // Git run as a process, as GitCli runs it in the app (stdout back, a failure with stderr).
    sealed class ProcessGit : IGit
    {
        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) => Run(repoOrWorktree, TimeSpan.FromSeconds(60), arguments);

        public async Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = repoOrWorktree, RedirectStandardOutput = true, RedirectStandardError = true };
            arguments.ToList().ForEach(info.ArgumentList.Add);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? Result.Success(await output) : Result.Failure<string>(await error is { Length: > 0 } said ? said : $"exit {process.ExitCode}");
        }
    }

    public WorkCarryTests()
    {
        Directory.CreateDirectory(temp);
        Git(temp, "init", "--bare", "-b", "main", "origin.git");
        Git(temp, "clone", "origin.git", "a");
        Configure(A);
        File.WriteAllText(Path.Combine(A, "lf.txt"), "one\ntwo\n");
        File.WriteAllText(Path.Combine(A, "b.txt"), "x\n");
        Git(A, "add", ".");
        Git(A, "commit", "-m", "base");
        Git(A, "push", "origin", "HEAD:main");
        Git(temp, "clone", "origin.git", "b");
        Configure(B);
    }

    string A => Path.Combine(temp, "a");
    string B => Path.Combine(temp, "b");
    string Package => Path.Combine(temp, "work.zip");

    void Configure(string folder)
    {
        Git(folder, "config", "user.email", "test@example.invalid");
        Git(folder, "config", "user.name", "Test");
        Git(folder, "config", "core.autocrlf", "false");
    }

    string Git(string folder, params string[] arguments)
    {
        var result = git.Run(folder, arguments).GetAwaiter().GetResult();
        Assert.True(result.IsSuccess, $"git {string.Join(" ", arguments)}: {(result.IsFailure ? result.Error : "")}");
        return result.Value.Trim();
    }

    public void Dispose()
    {
        // git marks its object files read-only, which Directory.Delete refuses.
        foreach (var file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(temp, recursive: true);
    }

    [Fact]
    public async Task A_change_of_line_endings_only_is_not_work()
    {
        File.WriteAllText(Path.Combine(A, "lf.txt"), "one\r\ntwo\r\n");

        var changed = await WorkCarry.Changed(git, A);
        var facts = await SessionMove.ReadWork(git, A);
        var packed = await WorkCarry.Pack(git, A, Package, "s1");

        Assert.Empty(changed.Value);
        Assert.False(facts.Dirty);
        Assert.True(SessionMove.NotPushed(A, facts).HasNoValue);
        Assert.True(packed.Value.HasNoValue);
        Assert.False(File.Exists(Package));
    }

    // Deskbar task 17444da3: a textconv driver (Git for Windows sends *.docx and *.pdf through astextplain) or
    // diff.relative must not hide a real change. Here the driver upper-cases the text, so "hello" to "HELLO" converts to the
    // same text; and diff.relative, read from a subfolder, would leave out a change at the top.
    [Fact]
    public async Task A_real_change_is_seen_through_textconv_and_diff_relative()
    {
        File.WriteAllText(Path.Combine(A, ".git", "info", "attributes"), "*.zz diff=upper\n");
        Git(A, "config", "diff.upper.textconv", "tr a-z A-Z <");
        Git(A, "config", "diff.relative", "true");
        File.WriteAllText(Path.Combine(A, "note.zz"), "hello\n");
        Directory.CreateDirectory(Path.Combine(A, "sub"));
        File.WriteAllText(Path.Combine(A, "sub", "keep.txt"), "k\n");
        Git(A, "add", ".");
        Git(A, "commit", "-m", "more");
        File.WriteAllText(Path.Combine(A, "note.zz"), "HELLO\n");

        var changed = await WorkCarry.Changed(git, Path.Combine(A, "sub"));
        var facts = await SessionMove.ReadWork(git, Path.Combine(A, "sub"));

        Assert.Equal(["note.zz"], changed.Value);
        Assert.True(facts.Dirty);
    }

    [Fact]
    public async Task Commits_changes_and_untracked_files_arrive_in_the_other_clone()
    {
        File.WriteAllText(Path.Combine(A, "b.txt"), "x\ny\n");
        Git(A, "commit", "-am", "local");
        File.WriteAllText(Path.Combine(A, "b.txt"), "x\ny\nz\n");
        File.WriteAllBytes(Path.Combine(A, "pic.bin"), [0, 1, 2, 255]);
        Git(A, "add", "pic.bin");
        Directory.CreateDirectory(Path.Combine(A, "notes"));
        File.WriteAllText(Path.Combine(A, "notes", "todo.md"), "later\n");
        var head = Git(A, "rev-parse", "HEAD");

        var packed = await WorkCarry.Pack(git, A, Package, "s1");
        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsSuccess, applied.IsFailure ? applied.Error : "");
        var work = packed.Value.Value;
        Assert.Equal(1, work.Commits);
        Assert.Equal(["b.txt", "pic.bin"], work.Changed.Order());
        Assert.Equal(["notes/todo.md"], work.Untracked);
        Assert.Equal(head, Git(B, "rev-parse", "HEAD"));
        Assert.Equal("x\ny\nz\n", File.ReadAllText(Path.Combine(B, "b.txt")));
        Assert.Equal([0, 1, 2, 255], File.ReadAllBytes(Path.Combine(B, "pic.bin")));
        Assert.Equal("later\n", File.ReadAllText(Path.Combine(B, "notes", "todo.md")));
        // The source keeps everything, and a backup ref of it.
        Assert.Equal("x\ny\nz\n", File.ReadAllText(Path.Combine(A, "b.txt")));
        Assert.NotEmpty(Git(A, "rev-parse", WorkCarry.BackupRefs + "s1"));
        // Nothing reached origin.
        Assert.NotEqual(head, Git(A, "rev-parse", "origin/main"));
    }

    [Fact]
    public async Task A_folder_with_changes_of_its_own_is_refused_and_left_as_it_was()
    {
        File.WriteAllText(Path.Combine(A, "b.txt"), "from a\n");
        File.WriteAllText(Path.Combine(B, "b.txt"), "b's own\n");
        await WorkCarry.Pack(git, A, Package, "s1");

        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsFailure);
        Assert.Contains("uncommitted changes of its own (b.txt)", applied.Error);
        Assert.Equal("b's own\n", File.ReadAllText(Path.Combine(B, "b.txt")));
    }

    [Fact]
    public async Task Work_carried_out_and_back_replaces_what_was_left_behind()
    {
        File.WriteAllText(Path.Combine(A, "b.txt"), "first\n");
        await WorkCarry.Pack(git, A, Package, "out");
        var first = await WorkCarry.Apply(git, B, Package);
        Assert.True(first.IsSuccess, first.IsFailure ? first.Error : "");
        // The session goes on in b, then comes back to a, which still holds what it carried out.
        File.WriteAllText(Path.Combine(B, "b.txt"), "first\nsecond\n");
        File.Delete(Package);
        await WorkCarry.Pack(git, B, Package, "back");

        var applied = await WorkCarry.Apply(git, A, Package);

        Assert.True(applied.IsSuccess, applied.IsFailure ? applied.Error : "");
        Assert.Equal("first\nsecond\n", File.ReadAllText(Path.Combine(A, "b.txt")));
    }

    [Fact]
    public async Task A_folder_with_commits_nobody_else_has_keeps_them()
    {
        File.WriteAllText(Path.Combine(A, "b.txt"), "a's\n");
        Git(A, "commit", "-am", "a's");
        File.WriteAllText(Path.Combine(B, "lf.txt"), "b's\n");
        Git(B, "commit", "-am", "b's");
        var mine = Git(B, "rev-parse", "HEAD");
        await WorkCarry.Pack(git, A, Package, "s1");

        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsFailure);
        Assert.Contains("1 commit that neither origin nor the carried work has", applied.Error);
        Assert.Equal(mine, Git(B, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task An_untracked_file_with_other_content_is_not_overwritten()
    {
        File.WriteAllText(Path.Combine(A, "new.txt"), "a's\n");
        File.WriteAllText(Path.Combine(B, "new.txt"), "b's\n");
        await WorkCarry.Pack(git, A, Package, "s1");

        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsFailure);
        Assert.Equal("b's\n", File.ReadAllText(Path.Combine(B, "new.txt")));
    }

    [Fact]
    public async Task A_branch_never_pushed_arrives_under_its_name_in_a_detached_folder()
    {
        Git(A, "switch", "-c", "topic");
        File.WriteAllText(Path.Combine(A, "b.txt"), "topic\n");
        Git(A, "commit", "-am", "topic");
        Git(B, "switch", "--detach", "origin/main");
        await WorkCarry.Pack(git, A, Package, "s1");

        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsSuccess, applied.IsFailure ? applied.Error : "");
        Assert.Equal("topic", Git(B, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal(Git(A, "rev-parse", "HEAD"), Git(B, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Untracked_files_past_the_budget_stay_and_are_named()
    {
        File.WriteAllBytes(Path.Combine(A, "big.bin"), new byte[WorkCarry.UntrackedBudget + 1]);
        File.WriteAllText(Path.Combine(A, "small.txt"), "s\n");

        var packed = await WorkCarry.Pack(git, A, Package, "s1");

        var work = packed.Value.Value;
        Assert.Equal(["small.txt"], work.Untracked);
        Assert.Equal(["big.bin"], work.LeftBehind);
        Assert.Contains("big.bin", work.Stayed);
    }

    [Fact]
    public async Task A_rename_arrives_as_a_rename_not_a_copy()
    {
        Git(A, "mv", "b.txt", "c.txt");
        await WorkCarry.Pack(git, A, Package, "s1");

        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsSuccess, applied.IsFailure ? applied.Error : "");
        Assert.False(File.Exists(Path.Combine(B, "b.txt")));
        Assert.Equal("x\n", File.ReadAllText(Path.Combine(B, "c.txt")));
    }

    [Fact]
    public async Task A_file_of_the_folders_own_in_the_way_of_a_carried_commit_is_not_overwritten()
    {
        File.WriteAllText(Path.Combine(A, "notes.md"), "theirs\n");
        Git(A, "add", "notes.md");
        Git(A, "commit", "-m", "notes");
        File.WriteAllText(Path.Combine(B, "notes.md"), "MINE\n");
        await WorkCarry.Pack(git, A, Package, "s1");

        var applied = await WorkCarry.Apply(git, B, Package);

        Assert.True(applied.IsFailure);
        Assert.Contains("notes.md", applied.Error);
        Assert.Equal("MINE\n", File.ReadAllText(Path.Combine(B, "notes.md")));
    }
}
