using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The MCP servers' checkbox card under Deskbar's start question (Deskbar task 8495fd3e): one ticked row per server, a click
// unticks one, and "Start with the ticked" hands over exactly the ticked names.
public partial class TasksBoardTests
{
    static readonly IReadOnlyList<string> McpServers = ["grafana", "graylog", "context7"];

    // A task that waits on Deskbar's MCP question, its page open on the Inbox; the card's picks land in `picked`.
    static (Board Board, Guid Task) McpPage(List<IReadOnlyList<string>> picked)
    {
        Board? board = null;
        var t = Build(
            mcpServers: id => board!.Tasks.Board.Tasks.TryFirst(x => x.Id == id) is { HasValue: true } task && McpQuestion.Asks(task.Value) ? McpServers : [],
            mcpPick: (_, ticked) =>
            {
                picked.Add(ticked);
                return Result.Success();
            });
        board = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, McpQuestion.Text(@"C:\repos\stock", McpServers), TaskComment.DeskbarAuthor, McpQuestion.Options).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        return (t, id);
    }

    static Border? McpCardOf(Board t) =>
        t.Window.InboxPageContent is { } page
            ? Inside(page).OfType<Border>().FirstOrDefault(b => b.Tag as string == TasksWindow.McpCardTag)
            : null;

    [Fact]
    public void Mcp_card_lists_every_waiting_server_ticked() => StaThread.Run(() =>
    {
        var (t, _) = McpPage([]);
        using var _board = t;

        var card = McpCardOf(t);
        Assert.NotNull(card);
        var rows = Inside(card!).OfType<Button>().Where(b => b.Tag as string == TasksWindow.McpServerTag).ToList();
        Assert.Equal(3, rows.Count);
        McpServers.ToList().ForEach(name => Assert.True(HasButtonNamed(card!, $"{name}, ticked")));
        Assert.True(HasButtonNamed(card!, $"{TasksWindow.McpStartText} (all 3)"));
    });

    [Fact]
    public void Mcp_card_start_hands_over_only_the_ticked_servers() => StaThread.Run(() =>
    {
        var picked = new List<IReadOnlyList<string>>();
        var (t, _) = McpPage(picked);
        using var _board = t;

        Click(ButtonNamed(McpCardOf(t)!, "graylog, ticked"));
        var card = McpCardOf(t)!;
        Assert.True(HasButtonNamed(card, "graylog, not ticked"));
        Click(ButtonNamed(card, $"{TasksWindow.McpStartText} (2 of 3)"));

        Assert.Equal(["grafana", "context7"], Assert.Single(picked));
    });

    [Fact]
    public void Mcp_card_untick_all_starts_with_none() => StaThread.Run(() =>
    {
        var picked = new List<IReadOnlyList<string>>();
        var (t, _) = McpPage(picked);
        using var _board = t;

        Click(ButtonNamed(McpCardOf(t)!, "Untick all"));
        Click(ButtonNamed(McpCardOf(t)!, $"{TasksWindow.McpStartText} (none)"));

        Assert.Empty(Assert.Single(picked));
    });

    // Another question on the task (a session's own ask): the card is not drawn, its buttons are the question's own.
    [Fact]
    public void Mcp_card_not_drawn_without_the_question() => StaThread.Run(() =>
    {
        Board? board = null;
        var t = Build(
            mcpServers: id => board!.Tasks.Board.Tasks.TryFirst(x => x.Id == id) is { HasValue: true } task && McpQuestion.Asks(task.Value) ? McpServers : [],
            mcpPick: (_, _) => Result.Success());
        board = t;
        using var _board = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "Merge it?", Maybe.From("s1"), ["Merge it", "Not yet"]).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));

        Assert.Null(McpCardOf(t));
    });
}
