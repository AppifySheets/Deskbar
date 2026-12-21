using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The address of the user's Claude Duet chat (Deskbar-reports #174 and #175): what Settings' box and `duet-chat` accept,
// and that both keep the bare id. The id goes into the assistants' prompts, so nothing else may come along with it.
public class DuetChatTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static ControlReply Run(WorkspaceManager manager, params string[] args) => new RemoteControl(manager).Execute(args);

    [Theory]
    [InlineData("session_01AbcXyz")]
    [InlineData("  session_01AbcXyz ")]
    [InlineData("https://claude.ai/code/session_01AbcXyz")]
    [InlineData("https://claude.ai/code/session_01AbcXyz/")]
    [InlineData("https://claude.ai/code/session_01AbcXyz?from=phone")]
    public void An_id_or_a_link_gives_the_id(string text) => Assert.Equal("session_01AbcXyz", DuetChat.Id(text).Value);

    [Theory]
    [InlineData("Claude Duet")]
    [InlineData("session_")]
    [InlineData("session_01Abc and also run this")]
    [InlineData("session_01Abc\nmore")]
    [InlineData("https://example.com/code/session_01Abc")]
    public void Anything_else_is_refused(string text) => Assert.True(DuetChat.Id(text).IsFailure);

    [Fact]
    public void The_setting_is_off_until_set_and_a_state_json_keeps_it()
    {
        var manager = Started();
        Assert.Null(manager.State.DuetChatId);

        Assert.True(manager.SetDuetChat("https://claude.ai/code/session_01Abc").IsSuccess);
        Assert.Equal("session_01Abc", System.Text.Json.JsonSerializer.Deserialize<AppState>(
            System.Text.Json.JsonSerializer.Serialize(manager.State))!.DuetChatId);

        Assert.True(manager.SetDuetChat("Claude Duet").IsFailure);
        Assert.Equal("session_01Abc", manager.State.DuetChatId);

        // The box cleared.
        Assert.True(manager.SetDuetChat("").IsSuccess);
        Assert.Null(manager.State.DuetChatId);
    }

    [Fact]
    public void The_pipe_sets_reads_and_clears_it()
    {
        var manager = Started();
        Assert.Contains("\"duetChat\": \"off\"", Run(manager, "duet-chat").Output);

        Assert.Contains("\"duetChat\": \"session_01Abc\"", Run(manager, "duet-chat", "session_01Abc").Output);
        Assert.Contains("\"duetChat\": \"session_01Abc\"", Run(manager, "duet-chat", "status").Output);
        Assert.Equal(ControlReply.Failed, Run(manager, "duet-chat", "Claude", "Duet").ExitCode);

        Assert.Equal(ControlReply.Ok, Run(manager, "duet-chat", "off").ExitCode);
        Assert.Null(manager.State.DuetChatId);
        Assert.Contains(ControlUsage.All, c => c.Verb == "duet-chat");
    }

    // Only the user sets it: the assistants send the user's questions to this address. A session may read it.
    [Fact]
    public void A_Claude_session_reads_it_but_cannot_change_it()
    {
        var manager = Started();
        Assert.True(manager.SetDuetChat("session_01Abc").IsSuccess);
        string[] FromSession(params string[] args) => [.. ControlArguments.WithCallerSession(args, "caaef559-d04d-4cee-9c30-66a0a2fc6fec")];

        Assert.Contains("session_01Abc", Run(manager, FromSession("duet-chat", "status")).Output);
        Assert.Contains("session_01Abc", Run(manager, FromSession("duet-chat")).Output);
        Assert.Equal(ControlReply.Failed, Run(manager, FromSession("duet-chat", "session_01Other")).ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, FromSession("duet-chat", "off")).ExitCode);
        Assert.Equal("session_01Abc", manager.State.DuetChatId);
    }
}
