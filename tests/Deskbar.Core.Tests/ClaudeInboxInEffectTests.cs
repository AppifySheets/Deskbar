using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// AppState.ClaudeInboxInEffect: the Claude inbox runs where sessions keep their tasks, except on a PC that runs sessions
// for another one with a client paired. A server that took a labelled thread made its task on its own board, where nobody
// looks (stock PR 754, 2026-12-13); the comment on the method has the full story.
public class ClaudeInboxInEffectTests
{
    [Fact]
    public void The_inbox_runs_on_a_PC_that_keeps_tasks_and_serves_nobody() =>
        Assert.True(AppState.Empty.ClaudeInboxInEffect(clientPaired: false));

    [Fact]
    public void A_PC_that_runs_sessions_for_a_paired_client_takes_no_thread() =>
        Assert.False((AppState.Empty with { RemoteServer = true }).ClaudeInboxInEffect(clientPaired: true));

    [Fact]
    public void A_server_with_nobody_paired_keeps_its_inbox() =>
        Assert.True((AppState.Empty with { RemoteServer = true }).ClaudeInboxInEffect(clientPaired: false));

    [Fact]
    public void Tasks_switched_off_keep_the_inbox_off() =>
        Assert.False((AppState.Empty with { NoClaudeTasks = true }).ClaudeInboxInEffect(clientPaired: false));
}
