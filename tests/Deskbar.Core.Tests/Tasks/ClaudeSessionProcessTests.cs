using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Which claude process runs a session, from its command line (ClaudeSessionProcess, Deskbar-reports #32). The command
// lines are the ones measured on Windows on 2026-12-04.
public sealed class ClaudeSessionProcessTests
{
    const string Id = "06904f81-e558-47b0-82f3-b6deb7063a40";

    const string Session =
        """C:\Users\me\.local\bin\claude.exe --session-id 06904f81-e558-47b0-82f3-b6deb7063a40 --model opus --settings "{\"remoteControlAtStartup\":false}" "--name=Report 32" "Deskbar task 0876753f: do it" """;

    const string PtyHost =
        """C:\Users\me\.local\bin\claude.exe --bg-pty-host \\.\pipe\cc-daemon-37b43e613ddb8ec4-pty-06904f81 200 50 -- """ + Session;

    [Fact]
    public void The_pty_host_and_the_session_under_it_both_run_the_session()
    {
        Assert.True(ClaudeSessionProcess.Runs(PtyHost, Id));
        Assert.True(ClaudeSessionProcess.Runs(Session, Id));
    }

    [Theory]
    [InlineData(@"claude.exe --resume 06904f81-e558-47b0-82f3-b6deb7063a40")]
    [InlineData(@"claude.exe -r 06904f81-e558-47b0-82f3-b6deb7063a40")]
    [InlineData(@"claude.exe --session-id=06904f81-e558-47b0-82f3-b6deb7063a40")]
    [InlineData(@"claude.exe --session-id 06904F81-E558-47B0-82F3-B6DEB7063A40")]
    public void Every_way_of_naming_the_id_counts_whatever_its_case(string commandLine) =>
        Assert.True(ClaudeSessionProcess.Runs(commandLine, Id));

    [Fact]
    public void A_different_session_id_does_not_match() =>
        Assert.False(ClaudeSessionProcess.Runs(Session, "11111111-1111-1111-1111-111111111111"));

    // A prompt is ONE argument; one that quotes another session's id (a manager's briefing does) is not that session.
    [Fact]
    public void A_prompt_that_merely_quotes_the_id_does_not_match() =>
        Assert.False(ClaudeSessionProcess.Runs(
            """claude.exe --session-id 11111111-1111-1111-1111-111111111111 "please run claude --resume 06904f81-e558-47b0-82f3-b6deb7063a40" """, Id));

    [Fact]
    public void An_empty_id_matches_nothing() =>
        Assert.False(ClaudeSessionProcess.Runs(Session, ""));

    [Fact]
    public void Arguments_splits_like_Windows_does()
    {
        var args = ClaudeSessionProcess.Arguments("""a "b c" "--name=Report 32" \"q\" """);

        Assert.Equal(["a", "b c", "--name=Report 32", "\"q\""], args);
    }

    // CommandLineToArgvW's backslash rule (review of Deskbar-reports #32): backslashes count only before a quote. 2n then
    // a quote give n backslashes and the quote toggles quoting; 2n+1 give n backslashes and a literal quote.
    [Theory]
    [InlineData("""a\\\"b""", "a\\\"b")]
    [InlineData("""a\"b""", "a\"b")]
    [InlineData("""a\\b""", "a\\\\b")]
    [InlineData("""C:\dir\file""", "C:\\dir\\file")]
    [InlineData("""\\server\share""", "\\\\server\\share")]
    [InlineData("""
                "C:\dir\\"
                """, "C:\\dir\\")]
    [InlineData("""
                "a\\\\"
                """, "a\\\\")]
    public void Backslashes_follow_the_Windows_rule(string commandLine, string argument) =>
        Assert.Equal([argument], ClaudeSessionProcess.Arguments(commandLine));

    // A quoted folder ending in a backslash closes its quotes; the prompt after it stays one argument, so the `--resume`
    // it mentions is not read as the flag. Read every \" as a literal quote and the prompt fell apart into loose words.
    [Fact]
    public void A_quoted_folder_ending_in_a_backslash_keeps_the_prompt_whole()
    {
        var commandLine =
            """claude.exe --session-id 11111111-1111-1111-1111-111111111111 --add-dir "C:\dir\\" "please run claude --resume 06904f81-e558-47b0-82f3-b6deb7063a40" """;

        Assert.False(ClaudeSessionProcess.Runs(commandLine, Id));
        Assert.Equal(
            ["claude.exe", "--session-id", "11111111-1111-1111-1111-111111111111", "--add-dir", "C:\\dir\\",
                "please run claude --resume 06904f81-e558-47b0-82f3-b6deb7063a40"],
            ClaudeSessionProcess.Arguments(commandLine));
    }
}
