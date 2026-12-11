using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using static Deskbar.Core.Tests.HostedQuestionFixtures;

namespace Deskbar.Core.Tests;

// A hosted session's permission questions in the control (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md).
// The server registers the question of a session it runs for the paired client and answers the hook script's code as for a
// local question; the client turns the server's set into copies on its desk, for sessions on its own open tasks that THAT
// server runs, and leads a hosted dialog's question to the page only when the server relays cards.
public sealed class HostedQuestionControlTests : IDisposable
{
    const string Session = "abcdef12-3456-7890";
    const string Repo = @"C:\repos\proj1";
    const string Job = @"C:\Users\x\.claude\jobs\abcdef12";

    DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    readonly string box = Path.Combine(Path.GetTempPath(), "deskbar-hosted-rc-" + Guid.NewGuid().ToString("N"));
    readonly TaskService tasks;
    readonly PermissionDesk desk;
    static readonly Guid Server = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    public HostedQuestionControlTests()
    {
        tasks = new TaskService(new MemoryTaskStore(), () => now);
        desk = new PermissionDesk(box, () => now);
    }

    public void Dispose()
    {
        if (Directory.Exists(box)) Directory.Delete(box, true);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    WorkspaceManager Manager(bool permissions = true)
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        Assert.True(manager.SetClaudePermissions(permissions).IsSuccess);
        manager.SaveTasksPanel(TasksPanelState.Default with { Inbox = true });
        return manager;
    }

    // A control with the hosted switches the test sets; Hosted answers Pending for the session it is told hosted.
    RemoteControl Control(WorkspaceManager manager, bool relays = false, bool cardsRelayed = false, string? hostedSession = null) =>
        new(manager, tasks: tasks, permissions: desk,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                RelaysQuestions = _ => relays,
                CardsRelayed = _ => cardsRelayed,
                Hosted = caller => caller.SessionId == hostedSession ? new ControlReply(ControlReply.Pending, "ticket 1") : Maybe<ControlReply>.None,
            });

    string Slot(string name = "req-1-2")
    {
        Directory.CreateDirectory(Path.Combine(box, name));
        return name;
    }

    // The permission script's call for a background session, as the existing permission tests make it.
    static string[] Call(string slot, string json, string entry = "cli", string attended = "0", string? job = Job) =>
        ["claude-permission", "--entry", entry, "--attended", attended, .. (job is null ? Array.Empty<string>() : ["--job", job]),
            "--from", Repo, "--slot", slot, "--json", json];

    // ---- the server ----

    [Fact]
    public void A_hosted_session_with_no_task_registers_a_relayed_question_and_the_code_is_answered()
    {
        var reply = Control(Manager(), relays: true).Execute(Call(Slot(), BashHook(Session)));

        Assert.Matches("^[0-9a-f]{32}\r\n$", reply.Output);
        var held = Assert.Single(desk.Relayed);
        Assert.Equal(Session, held.Request.SessionId);
        Assert.NotNull(held.RelayId);
    }

    [Fact]
    public void A_dialog_of_a_hosted_session_is_relayed_and_answers_the_dialog_word()
    {
        var reply = Control(Manager(), relays: true).Execute(Call(Slot(), DialogHook(Session)));

        Assert.Matches("^[0-9a-f]{32} dialog\r\n$", reply.Output);
        Assert.Single(desk.Relayed);
    }

    [Fact]
    public void A_session_the_server_does_not_relay_for_answers_nothing_as_before()
    {
        var reply = Control(Manager(), relays: false).Execute(Call(Slot(), BashHook(Session)));

        Assert.Equal("", reply.Output);
        Assert.Empty(desk.All);
    }

    [Fact]
    public void With_the_permission_setting_off_a_hosted_session_answers_nothing()
    {
        var reply = Control(Manager(permissions: false), relays: true).Execute(Call(Slot(), BashHook(Session)));

        Assert.Equal("", reply.Output);
        Assert.Empty(desk.All);
    }

    [Fact]
    public void A_headless_hosted_hook_answers_nothing()
    {
        var reply = Control(Manager(), relays: true).Execute(Call(Slot(), BashHook(Session), entry: "sdk-cli", job: null));

        Assert.Equal("", reply.Output);
        Assert.Empty(desk.All);
    }

    [Fact]
    public void A_hosted_sessions_stop_hook_forgets_the_question_the_server_relays()
    {
        var control = Control(Manager(), relays: true, hostedSession: Session);
        control.Execute(Call(Slot(), BashHook(Session)));
        Assert.Single(desk.Relayed);

        var stop = control.Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo, "--json",
            $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"Stop"}"""]);

        Assert.Equal(ControlReply.Pending, stop.ExitCode);
        Assert.Empty(desk.All);
    }

    // ---- the client ----

    // A session on an open task, said to run on the server (the client's board knows it by the host on its entry).
    void HostedTask(Guid? host = null, string session = Session)
    {
        tasks.RunsOn(session, host ?? Server);
        Assert.True(tasks.Create("Remote work", Maybe<Guid>.None, tasks.NewSession(session, Repo)).IsSuccess);
    }

    static HostedQuestion Question(string session = Session, string? hook = null, long heldMs = 60_000) =>
        new(Guid.NewGuid(), Guid.NewGuid(), session, hook ?? BashHook(session), heldMs);

    [Fact]
    public void A_question_from_the_server_that_runs_the_session_becomes_a_copy()
    {
        HostedTask();
        var question = Question();

        Control(Manager()).HostedQuestions(Server, [question]);

        var copy = Assert.Single(desk.All);
        Assert.True(copy.IsCopy);
        Assert.Equal(Server, copy.Host);
        Assert.Equal(PermissionDesk.CopySlot(question.Id), copy.Slot);
        Assert.Equal(now + TimeSpan.FromSeconds(60), copy.Until);
    }

    [Fact]
    public void A_question_for_a_session_another_server_runs_is_not_copied()
    {
        HostedTask(host: Guid.NewGuid());

        Control(Manager()).HostedQuestions(Server, [Question()]);

        Assert.Empty(desk.All);
    }

    [Fact]
    public void A_question_for_a_session_on_no_task_is_not_copied()
    {
        tasks.RunsOn(Session, Server);

        Control(Manager()).HostedQuestions(Server, [Question()]);

        Assert.Empty(desk.All);
    }

    [Fact]
    public void With_the_permission_setting_off_no_copy_is_made()
    {
        HostedTask();

        Control(Manager(permissions: false)).HostedQuestions(Server, [Question()]);

        Assert.Empty(desk.All);
    }

    [Fact]
    public void A_question_whose_hook_is_for_another_session_is_not_copied()
    {
        HostedTask();

        Control(Manager()).HostedQuestions(Server, [Question(hook: BashHook("someone-else"))]);

        Assert.Empty(desk.All);
    }

    [Fact]
    public void A_second_set_without_the_question_removes_the_copy()
    {
        HostedTask();
        var control = Control(Manager());
        control.HostedQuestions(Server, [Question()]);
        Assert.Single(desk.All);

        control.HostedQuestions(Server, []);

        Assert.Empty(desk.All);
    }

    // ---- a dialog asked while this PC was away (the plan's R7): its copy puts its question on the task ----

    [Fact]
    public void A_dialog_copy_with_no_question_placed_puts_the_page_led_question_on_its_task()
    {
        HostedTask();

        Control(Manager()).HostedQuestions(Server, [Question(hook:
            $$"""{"session_id":"{{Session}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"default","hook_event_name":"PermissionRequest","tool_name":"AskUserQuestion","tool_input":{{ColourInput}}}""")]);

        Assert.Equal($"{DialogQuestion.PageLead} Pick a colour (Red / Blue)", tasks.Board.Tasks.Single().Question.Value);
    }

    [Fact]
    public void A_plan_copy_with_no_question_placed_puts_the_plan_question_on_its_task()
    {
        HostedTask();

        Control(Manager()).HostedQuestions(Server, [Question(hook:
            $$$"""{"session_id":"{{{Session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"plan","hook_event_name":"PermissionRequest","tool_name":"ExitPlanMode","tool_input":{"plan":"# Fix the bar\n\n1. Do it"}}""")]);

        Assert.StartsWith(SessionPrompt.PlanOnCardLead, tasks.Board.Tasks.Single().Question.Value);
    }

    // ---- where a hosted dialog's question says to answer (CardDraws) ----

    string DialogLead(bool cardsRelayed)
    {
        HostedTask();
        var control = Control(Manager(), cardsRelayed: cardsRelayed);
        control.Execute(["claude-hook", "--entry", "cli", "--attended", "1", "--from", Repo, "--json",
            $$"""{"session_id":"{{Session}}","transcript_path":"t","cwd":"C:\\repos\\proj1","hook_event_name":"PreToolUse","tool_name":"AskUserQuestion","tool_input":{{ColourInput}}}"""]);
        return tasks.Board.Tasks.Single().Question.Value;
    }

    [Fact]
    public void A_hosted_dialog_question_leads_to_the_page_when_the_server_relays_cards() =>
        Assert.Equal($"{DialogQuestion.PageLead} Pick a colour (Red / Blue)", DialogLead(cardsRelayed: true));

    [Fact]
    public void A_hosted_dialog_question_leads_to_the_terminal_when_it_does_not() =>
        Assert.Equal($"{DialogQuestion.Lead} Pick a colour (Red / Blue)", DialogLead(cardsRelayed: false));
}
