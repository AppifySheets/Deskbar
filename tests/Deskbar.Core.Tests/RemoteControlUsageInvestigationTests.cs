using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// THE USAGE INVESTIGATOR'S PIPE FORMS (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md,
// RemoteControl.Usage.cs): `usage investigate` hands a trip to the app, `usage alert` is the investigator's one alert to
// the manager (or the urgent flag when there is none), the two settings read and set, and the investigator's SessionStart
// gets its session id instead of the offer to join a task. A real TaskService on a fixed clock, the app's halves faked.
public sealed class RemoteControlUsageInvestigationTests
{
    const string InvestigatorDir = @"C:\State\usage-investigator";
    const string Session = "aaaaaaaa-1111-2222-3333-444444444444";

    static readonly DateTimeOffset now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly TaskService tasks = new(new MemoryTaskStore(), () => now);

    // What the fakes were handed: the notes `usage investigate` passed on, and the wakes ManagerAlert was asked for.
    readonly List<string> investigated = [];
    readonly List<string> alerts = [];
    readonly List<WakeReason> alertReasons = [];

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        return manager;
    }

    // A control whose app half records what it is asked; `managerToday` false makes ManagerAlert fail as with no manager.
    ControlReply Run(WorkspaceManager manager, bool managerToday, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, longPath: p => p,
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    InvestigatorFolder = InvestigatorDir,
                    UsageInvestigate = note => { investigated.Add(note); return Result.Success("Task 1234 holds the investigation"); },
                    ManagerAlert = (text, reason) => { alertReasons.Add(reason); if (!managerToday) return Result.Failure("there is no manager session today"); alerts.Add(text); return Result.Success(); },
                })
            .Execute(args);

    ControlReply Run(WorkspaceManager manager, params string[] args) => Run(manager, true, args);

    // `usage alert` as the client sends it from the investigator's folder: the folder appended last
    // (ControlArguments.WithCallerFolder), which the server checks before anything else.
    ControlReply Alert(WorkspaceManager manager, bool managerToday, params string[] words) =>
        Run(manager, managerToday, [.. ControlArguments.WithCallerFolder(["usage", "alert", .. words], InvestigatorDir)]);

    ControlReply Alert(WorkspaceManager manager, params string[] words) => Alert(manager, true, words);

    static JsonElement Json(ControlReply reply)
    {
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        return JsonDocument.Parse(reply.Output).RootElement;
    }

    // An open investigation whose session is `Session`, on a task in the Deskbar workspace.
    TaskItem Investigating(WorkspaceManager manager, bool alerted = false)
    {
        var task = tasks.AddNote("Usage alarm 12:00: by hand", manager.State.Workspaces.Single(w => w.Name == "Deskbar").Id).Value;
        manager.SetUsageInvestigations([new UsageInvestigation(task.Id, UsageTrip.Manual, now) { Started = true, SessionId = Session, Alerted = alerted }], now);
        return task;
    }

    // --- usage investigate ---

    [Fact]
    public void Investigate_hands_the_note_to_the_app_and_says_what_it_did()
    {
        var reply = Json(Run(Started(), "usage", "investigate", "after", "the", "reset"));

        Assert.Equal(["after the reset"], investigated);
        Assert.Equal("Task 1234 holds the investigation", reply.GetProperty("usage").GetString());
    }

    [Fact]
    public void Investigate_takes_no_note_too()
    {
        Json(Run(Started(), "usage", "investigate"));

        Assert.Equal([""], investigated);
    }

    // --- usage alert ---

    [Fact]
    public void The_investigator_alerts_the_manager_once()
    {
        var manager = Started();
        var task = Investigating(manager);

        var said = Json(Alert(manager, "stall nudge woke 6 sessions, 14 points", "--session", Session));

        Assert.Contains("wakes the manager", said.GetProperty("usage").GetString());
        var wake = Assert.Single(alerts);
        Assert.StartsWith($"{ManagerWakes.Prefix} Usage alert: stall nudge woke 6 sessions, 14 points", wake);
        Assert.Contains(task.Id.ToString()[..8], wake);
        Assert.True(manager.State.UsageInvestigations!.Single().Alerted);
        Assert.False(tasks.Board.Tasks.Single().Urgent);

        // The second is refused and wakes nothing.
        var again = Alert(manager, "and again", "--session", Session);
        Assert.NotEqual(ControlReply.Ok, again.ExitCode);
        Assert.Contains("already sent its usage alert", again.Output);
        Assert.Single(alerts);
    }

    [Fact]
    public void With_no_manager_today_the_task_is_marked_urgent_instead()
    {
        var manager = Started();
        Investigating(manager);

        var said = Json(Alert(manager, false, "a loop", "--session", Session));

        Assert.Contains("marked urgent", said.GetProperty("usage").GetString());
        Assert.Empty(alerts);
        Assert.True(tasks.Board.Tasks.Single().Urgent);
        Assert.True(manager.State.UsageInvestigations!.Single().Alerted);
    }

    [Fact]
    public void Another_session_may_not_alert()
    {
        var manager = Started();
        Investigating(manager);

        var refused = Alert(manager, "boo", "--session", "bbbbbbbb-0000-0000-0000-000000000000");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("only for Deskbar's usage investigator", refused.Output);
        Assert.Empty(alerts);
        Assert.False(manager.State.UsageInvestigations!.Single().Alerted);
    }

    [Theory]
    [InlineData("no session given")]
    [InlineData("--session", Session)]
    public void An_alert_needs_its_text_and_its_session(params string[] words)
    {
        var manager = Started();
        Investigating(manager);

        var refused = Alert(manager, words);

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("usage alert", refused.Output);
        Assert.Empty(alerts);
    }

    [Fact]
    public void A_done_investigation_may_not_alert()
    {
        var manager = Started();
        var task = Investigating(manager);
        Assert.True(tasks.MarkDone(task.Id).IsSuccess);

        var refused = Alert(manager, "late", "--session", Session);

        Assert.Contains("done or closed", refused.Output);
        Assert.Empty(alerts);
    }

    // Review, risk 4: the session id alone is not enough. Another session that read the investigator's id from its task is
    // refused when it runs from its own folder, and so is a call with no folder, which no client sends.
    [Theory]
    [InlineData(@"C:\repos\other")]
    [InlineData(null)]
    public void An_alert_from_outside_the_investigators_folder_is_refused(string? folder)
    {
        var manager = Started();
        Investigating(manager);
        string[] words = ["usage", "alert", "boo", "--session", Session];

        var refused = Run(manager, folder is null ? words : [.. ControlArguments.WithCallerFolder(words, folder)]);

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("run from its own folder", refused.Output);
        Assert.Empty(alerts);
        Assert.False(manager.State.UsageInvestigations!.Single().Alerted);
    }

    // The client tags `usage alert` with its folder, last even after a typed one, and leaves the other usage forms alone.
    [Fact]
    public void Only_the_alert_is_told_the_callers_folder()
    {
        Assert.Equal(["usage", "alert", "x", "--from", @"C:\typed", "--from", @"C:\work"],
            ControlArguments.WithCallerFolder(["usage", "alert", "x", "--from", @"C:\typed"], @"C:\work"));
        Assert.Equal(["usage"], ControlArguments.WithCallerFolder(["usage"], @"C:\work"));
        Assert.Equal(["usage", "investigate", "a note"], ControlArguments.WithCallerFolder(["usage", "investigate", "a note"], @"C:\work"));
    }

    // --- the settings ---

    [Fact]
    public void The_model_reads_sonnet_until_set()
    {
        var manager = Started();

        Assert.Equal("sonnet", Json(Run(manager, "usage-investigator-model")).GetProperty("usageInvestigatorModel").GetString());
        Assert.Equal("haiku", Json(Run(manager, "usage-investigator-model", "haiku")).GetProperty("usageInvestigatorModel").GetString());
        Assert.Equal("haiku", manager.State.UsageInvestigatorModelInEffect);
    }

    [Fact]
    public void The_days_cap_reads_four_until_set_and_takes_zero()
    {
        var manager = Started();

        Assert.Equal(4, Json(Run(manager, "usage-investigations-per-day")).GetProperty("usageInvestigationsPerDay").GetInt32());
        Assert.Equal(0, Json(Run(manager, "usage-investigations-per-day", "0")).GetProperty("usageInvestigationsPerDay").GetInt32());
        Assert.Equal(7, Json(Run(manager, "usage-investigations-per-day", "7")).GetProperty("usageInvestigationsPerDay").GetInt32());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("many")]
    public void The_days_cap_refuses_what_is_no_count(string bad)
    {
        var manager = Started();

        Assert.NotEqual(ControlReply.Ok, Run(manager, "usage-investigations-per-day", bad).ExitCode);
        Assert.Equal(4, manager.State.UsageInvestigationsPerDayInEffect);
    }

    [Fact]
    public void Each_form_is_in_the_usage_list()
    {
        var usage = ControlUsage.LineFor("usage");

        Assert.Contains("usage investigate", usage);
        Assert.Contains("usage alert <text>|- --session <session>", usage);
        Assert.Contains("usage-investigator-model", ControlUsage.LineFor("usage-investigator-model"));
        Assert.Contains("usage-investigations-per-day", ControlUsage.LineFor("usage-investigations-per-day"));
    }

    // --- the client: stdin and the trace ---

    [Fact]
    public void An_alerts_dash_is_read_from_stdin() =>
        Assert.Equal(["usage", "alert", "it looped\n14 points", "--session", Session],
            ControlArguments.WithTextInput(["usage", "alert", "-", "--session", Session], () => "it looped\n14 points\r\n"));

    [Fact]
    public void An_alerts_text_is_traced_as_its_length()
    {
        var traced = ControlArguments.ForTrace(["usage", "alert", "secret finding", "--session", Session]);

        Assert.DoesNotContain("secret", traced);
        Assert.StartsWith("usage alert", traced);
    }

    // --- the investigator's SessionStart ---

    // Review, risk 5: Deskbar stops the investigator once its question is up, its SessionEnd ends its entry on the task,
    // and the resume Petre's answer brings puts it back on the task, so its `task` commands work at once.
    [Fact]
    public void A_resumed_investigator_is_back_on_its_task()
    {
        var manager = Started();
        var task = Investigating(manager);
        Assert.True(tasks.Join(task.Id, tasks.NewSession(Session, InvestigatorDir)).IsSuccess);
        tasks.SessionEnded(Session);
        Assert.True(tasks.Board.TaskOf(Session).HasNoValue);

        var reply = Run(manager, "claude-hook", "--entry", "claude-vscode", "--from", InvestigatorDir,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\State\\usage-investigator","hook_event_name":"SessionStart","source":"resume"}""");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains(UsageInvestigator.SessionStartLine(Session), reply.Output);
        Assert.Equal(task.Id, tasks.Board.TaskOf(Session).Value.Id);
    }

    [Fact]
    public void The_investigators_session_start_gets_its_id_not_the_join_offer()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", manager.State.Workspaces.Single(w => w.Name == "Deskbar").Id);

        var reply = Run(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", InvestigatorDir,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\State\\usage-investigator","hook_event_name":"SessionStart","source":"startup"}""");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains(UsageInvestigator.SessionStartLine(Session), reply.Output);
        Assert.DoesNotContain("Fix the strip", reply.Output);
        Assert.DoesNotContain("task join", reply.Output);
    }
}
