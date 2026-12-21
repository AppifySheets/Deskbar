using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Which uncommitted changes of a shared checkout a session made (SessionEdits, Deskbar-reports #176).
public class SessionEditsTests
{
    const string Main = @"E:\repos\x";
    static readonly DateTimeOffset Start = new(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);

    static DateTimeOffset At(int seconds) => Start.AddSeconds(seconds);

    // The two transcript lines of one call: the assistant's tool_use and the user line with its result.
    static string[] Call(int from, int to, string tool, object input, bool failed = false, string cwd = Main) =>
    [
        JsonSerializer.Serialize(new { cwd, timestamp = At(from), message = new { content = new[] { new { type = "tool_use", id = $"{tool}{from}", name = tool, input } } } }),
        JsonSerializer.Serialize(new { cwd, timestamp = At(to), message = new { content = new[] { new { type = "tool_result", tool_use_id = $"{tool}{from}", is_error = failed } } } }),
    ];

    // The changed files the session made, when each was last written at the second given (a path left out is not there).
    static IReadOnlyList<string> Own(string[] lines, string[] changed, params (string Path, int At)[] written) =>
        SessionEdits.Of(lines, Main, changed, Times(written));

    static Func<string, Maybe<DateTimeOffset>> Times((string Path, int At)[] written) =>
        path => written.Where(w => $@"{Main}\{w.Path}".TrimEnd('\\') == path).Select(w => At(w.At)).TryFirst();

    // The report's case: runs that worked in the main checkout and changed nothing, beside changes made at another time.
    [Fact]
    public void Changes_written_while_the_session_ran_nothing_are_not_its_own()
    {
        var lines = Call(0, 10, "Bash", new { command = "git status; echo ResultsService.cs" }).Concat(Call(100, 110, "Bash", new { command = "ls" })).ToArray();

        Assert.Empty(Own(lines, ["src/ResultsService.cs"], (@"src\ResultsService.cs", -5000)));
        Assert.Empty(Own(lines, ["src/ResultsService.cs"], (@"src\ResultsService.cs", 50)));
        Assert.Empty(Own(lines, ["src/ResultsService.cs"], (@"src\ResultsService.cs", 5000)));
    }

    [Fact]
    public void A_file_written_while_a_command_ran_is_the_sessions()
    {
        Assert.Equal(["a.cs"], Own(Call(0, 10, "Bash", new { command = "sed -i s/x/y/ *.cs" }), ["a.cs", "b.cs"], ("a.cs", 5), ("b.cs", 60)));
        // A call that only reads writes nothing, whatever else changed meanwhile.
        Assert.Empty(Own(Call(0, 10, "Grep", new { pattern = "x" }), ["a.cs"], ("a.cs", 5)));
        Assert.Empty(Own(Call(0, 10, "mcp__serena__find_symbol", new { relative_path = "a.cs" }), ["a.cs"], ("a.cs", 5)));
        // One sent to the background, or cut off before its result, may have written until the transcript's end.
        var background = Call(0, 1, "Bash", new { command = "x", run_in_background = true }).Concat(Call(90, 91, "Read", new { file_path = "z" })).ToArray();
        Assert.Single(Own(background, ["a.cs"], ("a.cs", 60)));
        // Claude Code moved it to the background itself: only the result's line says so.
        var moved = new[]
        {
            Call(0, 1, "Bash", new { command = "x" })[0],
            JsonSerializer.Serialize(new { timestamp = At(1), toolUseResult = new { backgroundTaskId = "b1" }, message = new { content = new[] { new { type = "tool_result", tool_use_id = "Bash0" } } } }),
        }.Concat(Call(90, 91, "Read", new { file_path = "z" })).ToArray();
        Assert.Single(Own(moved, ["a.cs"], ("a.cs", 60)));
        var cutOff = Call(0, 1, "Bash", new { command = "x" }).Take(1).Concat(Call(90, 91, "Read", new { file_path = "z" })).ToArray();
        Assert.Single(Own(cutOff, ["a.cs"], ("a.cs", 60)));
    }

    // Written again by someone else since, so the time no longer tells: the editing call still does.
    [Fact]
    public void A_file_an_editing_call_names_is_the_sessions_however_late_it_was_written_again()
    {
        Assert.Single(Own(Call(0, 1, "Edit", new { file_path = "e:/repos/x/src/a.cs" }), ["src/a.cs"], (@"src\a.cs", 5000)));
        Assert.Single(Own(Call(0, 1, "mcp__serena__replace_content", new { relative_path = "src/a.cs" }), ["src/a.cs"], (@"src\a.cs", 5000)));
        // Refused or failed, read only, or the same path in a worktree: not an edit of this file.
        Assert.Empty(Own(Call(0, 1, "Edit", new { file_path = @"E:\repos\x\src\a.cs" }, failed: true), ["src/a.cs"], (@"src\a.cs", 5000)));
        Assert.Empty(Own(Call(0, 1, "Read", new { file_path = @"E:\repos\x\src\a.cs" }), ["src/a.cs"], (@"src\a.cs", 5000)));
        Assert.Empty(Own(Call(0, 1, "mcp__serena__replace_content", new { relative_path = "src/a.cs" }, cwd: Main + @"\.claude\worktrees\t"), ["src/a.cs"], (@"src\a.cs", 5000)));
    }

    [Fact]
    public void A_deleted_file_is_the_sessions_when_a_command_deletes_it_or_its_folder_changed_during_one()
    {
        Assert.Single(Own(Call(0, 10, "Bash", new { command = "rm src/a.cs" }), ["src/a.cs"], ("src", 5000)));
        Assert.Single(Own(Call(0, 10, "Bash", new { command = "rm -r src/old" }), ["src/old/a.cs"], ("src", 5)));
        Assert.Single(Own(Call(0, 10, "Bash", new { command = "git rm -r ./src/old/" }), ["src/old/a.cs"], ("src", 5000)));
        // Naming it, or deleting another file of that name, is not deleting it.
        Assert.Empty(Own(Call(0, 10, "Bash", new { command = "echo src/old/a.cs is deleted" }), ["src/old/a.cs"], ("src", 5000)));
        Assert.Empty(Own(Call(0, 10, "Bash", new { command = "rm other/a.cs" }), ["src/old/a.cs"], ("src", 5000)));
        Assert.Empty(Own(Call(0, 10, "Edit", new { file_path = "notes.md", new_string = "rm src/old/a.cs" }), ["src/old/a.cs"], ("src", 5000)));
    }

    // Serena rewrites its own project file when it opens a project, so only an edit by name makes it the session's.
    [Fact]
    public void Serenas_project_file_counts_only_when_it_was_edited_by_name()
    {
        Assert.Empty(Own(Call(0, 10, "Bash", new { command = "ls" }), [".serena/project.yml"], (@".serena\project.yml", 5)));
        Assert.Single(Own(Call(0, 10, "Edit", new { file_path = @"E:\repos\x\.serena\project.yml" }), [".serena/project.yml"], (@".serena\project.yml", 5)));
    }

    [Fact]
    public void Without_a_transcript_the_files_written_while_it_was_on_the_task_count()
    {
        var times = Times([("a.cs", 50), ("b.cs", 500), (@".serena\project.yml", 50)]);

        Assert.Equal(["a.cs"], SessionEdits.Within(At(0), At(100), Main, ["a.cs", "b.cs", ".serena/project.yml"], times));
    }
}
