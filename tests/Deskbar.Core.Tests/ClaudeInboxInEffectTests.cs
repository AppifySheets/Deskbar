using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// AppState.ClaudeInboxInEffect: the Claude inbox runs only on the main PC the person picked (MainPc in Core, Deskbar task
// 8875a256), never on a PC that runs sessions for another one, and nowhere before anybody picks. Every PC with the same gh
// login used to race for a labelled thread and an always-on server won it onto a board nobody reads (stock PR 754 on
// 2026-12-13, stock-deploy#595 on 2026-12-14); the comment on the method has the story.
public class ClaudeInboxInEffectTests
{
    static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Nobody_takes_before_a_main_PC_is_picked() =>
        Assert.False(AppState.Empty.ClaudeInboxInEffect(Me));

    [Fact]
    public void The_main_PC_takes() =>
        Assert.True((AppState.Empty with { MainPcId = Me }).ClaudeInboxInEffect(Me));

    [Fact]
    public void Another_PC_never_takes_while_one_is_main() =>
        Assert.False((AppState.Empty with { MainPcId = Other }).ClaudeInboxInEffect(Me));

    [Fact]
    public void A_server_never_takes_even_when_named_main() =>
        Assert.False((AppState.Empty with { MainPcId = Me, RemoteServer = true }).ClaudeInboxInEffect(Me));

    [Fact]
    public void Nothing_is_taken_while_sessions_do_not_keep_their_tasks() =>
        Assert.False((AppState.Empty with { MainPcId = Me, NoClaudeTasks = true }).ClaudeInboxInEffect(Me));
}
