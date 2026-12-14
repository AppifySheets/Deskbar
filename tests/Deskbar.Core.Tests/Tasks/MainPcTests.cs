using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The main PC (Deskbar task 8875a256; MainPc in Core): the gist file's JSON, who may be main, Manage's line, what this PC
// remembers of the last read (WorkspaceManager.RememberMainPc) and the `main-pc` pipe command.
public class MainPcTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    [Fact]
    public void The_gist_file_reads_back_what_was_written()
    {
        var mark = new MainPcMark(Other, "DESKTOP-EUMPUNP", Noon);
        Assert.Equal(mark, MainPc.Parse(MainPc.Json(mark)).Value);
        Assert.Contains("\"machineId\"", MainPc.Json(mark));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"machineId\":\"00000000-0000-0000-0000-000000000000\",\"name\":\"X\",\"setAt\":\"2026-12-14T12:00:00Z\"}")]
    public void A_broken_file_is_a_failure_not_nobody(string text) =>
        Assert.True(MainPc.Parse(text).IsFailure);

    [Fact]
    public void A_server_cannot_be_made_main()
    {
        Assert.True(MainPc.CanBeMain(AppState.Empty).IsSuccess);
        Assert.True(MainPc.CanBeMain(AppState.Empty with { RemoteServer = true }).IsFailure);
    }

    [Fact]
    public void The_line_tells_not_read_yet_from_nobody_picked()
    {
        var me = Guid.NewGuid();
        Assert.Contains("has not read", MainPc.Describe(AppState.Empty, me));
        Assert.Contains("No PC is the main one", MainPc.Describe(AppState.Empty with { MainPcReadAt = Noon }, me));
        Assert.Contains("This is the main PC", MainPc.Describe(AppState.Empty with { MainPcId = me, MainPcReadAt = Noon }, me));
        Assert.Contains("DESKTOP-EUMPUNP", MainPc.Describe(AppState.Empty with { MainPcId = Other, MainPcName = "DESKTOP-EUMPUNP" }, me));
    }

    [Fact]
    public void A_read_is_remembered_and_survives_a_restart()
    {
        var manager = Started();
        manager.RememberMainPc(new MainPcMark(manager.MachineId(), "HERE", Noon), Maybe.From("abc123"), Noon);

        var kept = System.Text.Json.JsonSerializer.Deserialize<AppState>(System.Text.Json.JsonSerializer.Serialize(manager.State))!;
        Assert.Equal(manager.MachineId(), kept.MainPcId);
        Assert.Equal("HERE", kept.MainPcName);
        Assert.Equal("abc123", kept.MainPcGistId);
        Assert.True(manager.State.ClaudeInboxInEffect(manager.MachineId()));

        // Another PC made main: this one stops on that read.
        manager.RememberMainPc(new MainPcMark(Other, "THERE", Noon), Maybe.From("abc123"), Noon.AddMinutes(1));
        Assert.False(manager.State.ClaudeInboxInEffect(manager.MachineId()));

        // The gist deleted: nobody is main, and nobody takes.
        manager.RememberMainPc(Maybe<MainPcMark>.None, Maybe<string>.None, Noon.AddMinutes(2));
        Assert.Null(manager.State.MainPcId);
        Assert.Null(manager.State.MainPcGistId);
    }

    [Fact]
    public void An_unchanged_read_does_not_rewrite_state_every_minute()
    {
        var manager = Started();
        manager.RememberMainPc(new MainPcMark(Other, "THERE", Noon), Maybe.From("g"), Noon);
        manager.RememberMainPc(new MainPcMark(Other, "THERE", Noon), Maybe.From("g"), Noon.AddMinutes(5));
        Assert.Equal(Noon, manager.State.MainPcReadAt);

        manager.RememberMainPc(new MainPcMark(Other, "THERE", Noon), Maybe.From("g"), Noon.AddHours(2));
        Assert.Equal(Noon.AddHours(2), manager.State.MainPcReadAt);
    }

    [Fact]
    public void Main_pc_status_answers_and_this_without_the_app_refuses()
    {
        var manager = Started();
        var status = new RemoteControl(manager).Execute(["main-pc"]);
        Assert.Equal(ControlReply.Ok, status.ExitCode);
        Assert.Contains("\"takesThreads\": false", status.Output);
        Assert.Equal(ControlReply.Failed, new RemoteControl(manager).Execute(["main-pc", "this"]).ExitCode);
    }

    [Fact]
    public void Main_pc_this_goes_through_the_app_and_is_refused_on_a_server()
    {
        var manager = Started();
        var calls = 0;
        var control = new RemoteControl(manager, makeMainPc: () =>
        {
            calls++;
            return Task.FromResult(Result.Success("made"));
        });
        var reply = control.Execute(["main-pc", "this"]);
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.NotNull(reply.Later);
        Assert.Equal(1, calls);

        Assert.True(manager.SetRemoteServer(true).IsSuccess);
        Assert.Equal(ControlReply.Failed, control.Execute(["main-pc", "this"]).ExitCode);
        Assert.Equal(1, calls);
    }
}
