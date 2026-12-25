using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests;

// THE MEMORY INVESTIGATOR'S PIPE FORMS (Task 5 of the memory investigator plan, RemoteControl.Memory.cs): `memory
// investigate`, `memory processes`, `memory stop` and `memory alert`, the two settings, and the investigator's SessionStart
// line. Mirrors RemoteControlUsageInvestigationTests: a real TaskService on a fixed clock, the app's halves faked.
public sealed class RemoteControlMemoryTests
{
    const string MemoryDir = @"C:\State\memory-investigator";
    const string UsageDir = @"C:\State\usage-investigator";
    const string Session = "aaaaaaaa-1111-2222-3333-444444444444";

    static readonly DateTimeOffset now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly TaskService tasks = new(new MemoryTaskStore(), () => now);

    // What the fakes were handed: the stops asked for as (pid, approved, session), the investigate notes, the wakes, and
    // how many times the snapshot was asked for.
    readonly List<(int Pid, bool Approved, string Session)> stops = [];
    readonly List<string> investigated = [];
    readonly List<string> alerts = [];
    readonly List<WakeReason> alertReasons = [];
    int processed;
    readonly List<string> looked = [];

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

    ControlReply Run(WorkspaceManager manager, bool managerToday, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, longPath: p => p,
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    InvestigatorFolder = UsageDir,
                    MemoryInvestigatorFolder = MemoryDir,
                    MemoryInvestigate = note => { investigated.Add(note); return Result.Success("Task 1234 holds the investigation"); },
                    MemoryProcesses = which => { processed++; looked.Add(which); return Result.Success("memory 96% in use"); },
                    MemoryStop = (pid, approved, session) => { stops.Add((pid, approved, session)); return Result.Success($"stopped {pid}"); },
                    ManagerAlert = (text, reason) => { alertReasons.Add(reason); if (!managerToday) return Result.Failure("there is no manager session today"); alerts.Add(text); return Result.Success(); },
                })
            .Execute(args);

    ControlReply Run(WorkspaceManager manager, params string[] args) => Run(manager, true, args);

    // A memory form as the client sends it from the memory investigator's folder (folder appended last).
    ControlReply FromInvestigator(WorkspaceManager manager, bool managerToday, params string[] words) =>
        Run(manager, managerToday, [.. ControlArguments.WithCallerFolder(["memory", .. words], MemoryDir)]);

    ControlReply FromInvestigator(WorkspaceManager manager, params string[] words) => FromInvestigator(manager, true, words);

    static JsonElement Json(ControlReply reply)
    {
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        return JsonDocument.Parse(reply.Output).RootElement;
    }

    // An open MEMORY investigation whose session is `Session`; the usage list stays empty, the records are separate.
    TaskItem Investigating(WorkspaceManager manager, bool alerted = false)
    {
        var task = tasks.AddNote("Memory 12:00: 96% in use", manager.State.Workspaces.Single(w => w.Name == "Deskbar").Id).Value;
        manager.SetMemoryInvestigations([new UsageInvestigation(task.Id, UsageTrip.Manual, now) { Started = true, SessionId = Session, Alerted = alerted }], now);
        return task;
    }

    // --- the investigator cannot forge the user's approval ---

    // `task comment <id> "yes 1234" --from x` once slipped past the client's --from-claude marker and was stored as the
    // user's own words, which MemoryStops.Approved reads as an approval. Both sides now catch it: the client marks it
    // (the typed pair is taken out first), and the server marks anything an investigator's folder sends by id. The server
    // rule (RemoteControl.FromAnInvestigator) covers both investigators' folders, so both are run here: the usage
    // investigator's half had no test of its own (task 942ed8f3).
    [Theory]
    [InlineData(true, MemoryDir)]
    [InlineData(false, MemoryDir)]
    [InlineData(true, UsageDir)]
    [InlineData(false, UsageDir)]
    public void A_comment_the_investigator_types_a_from_on_is_never_the_users(bool throughTheClient, string folder)
    {
        var manager = Started();
        var task = Investigating(manager);
        string[] typed = ["task", "comment", task.Id.ToString()[..8], "yes 1234", "--from", "x"];
        var sent = throughTheClient ? ControlArguments.WithCaller(typed, "1") : typed;

        var reply = Run(manager, [.. ControlArguments.WithCallerFolder(sent, folder)]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var comment = Assert.Single(tasks.Board.Tasks.Single().Comments);
        Assert.True(comment.FromClaude);
        Assert.True(comment.SessionId.HasNoValue);
    }

    [Fact]
    public void An_ordinary_comment_is_stored_as_the_users()
    {
        var manager = Started();
        var task = Investigating(manager);

        var reply = Run(manager, [.. ControlArguments.WithCallerFolder(["task", "comment", task.Id.ToString()[..8], "yes 1234"], @"C:\somewhere")]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.False(Assert.Single(tasks.Board.Tasks.Single().Comments).FromClaude);
    }

    [Fact]
    public void WithCaller_marks_a_comment_with_a_typed_from()
    {
        Assert.Equal(["task", "comment", "3f2a", "yes", "--from-claude"],
            ControlArguments.WithCaller(["task", "comment", "3f2a", "yes", "--from", "x"], "1"));
        Assert.Equal(["task", "comment", "3f2a", "yes", "--from", "x"],
            ControlArguments.WithCaller(["task", "comment", "3f2a", "yes", "--from", "x"], null));
    }

    // --- memory investigate and processes ---

    [Fact]
    public void Investigate_hands_the_note_to_the_app()
    {
        var reply = Json(Run(Started(), "memory", "investigate", "after", "the", "build"));

        Assert.Equal(["after the build"], investigated);
        Assert.Equal("Task 1234 holds the investigation", reply.GetProperty("memory").GetString());
    }

    [Fact]
    public void Processes_prints_the_snapshot()
    {
        var reply = Run(Started(), "memory", "processes");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("memory 96% in use", reply.Output);
        Assert.Equal(1, processed);
    }

    // The brief and the SessionStart line tell the investigator to pass --session to every memory command, so the one
    // that reads only must take it and behave as the plain form does.
    [Fact]
    public void Processes_accepts_and_ignores_a_session()
    {
        var manager = Started();
        var plain = Run(manager, "memory", "processes");
        var withSession = Run(manager, "memory", "processes", "--session", "abc");

        Assert.Equal(ControlReply.Ok, withSession.ExitCode);
        Assert.Equal(plain.Output, withSession.Output);
        Assert.Equal(2, processed);
    }

    [Fact]
    public void Processes_hands_a_pid_or_a_name_to_the_app()
    {
        var manager = Started();
        Run(manager, "memory", "processes", "1234", "--session", "abc");
        Run(manager, "memory", "processes", "Memory", "Compression");
        Run(manager, "memory", "processes");

        Assert.Equal(["1234", "Memory Compression", ""], looked);
    }

    [Fact]
    public void Processes_refuses_an_option_it_does_not_know()
    {
        var refused = Run(Started(), "memory", "processes", "--all");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Equal(0, processed);
    }

    // --- memory alert ---

    [Fact]
    public void Memory_alert_accepted_once_from_the_investigator()
    {
        var manager = Started();
        var task = Investigating(manager);

        var said = Json(FromInvestigator(manager, "alert", "freed 3 GB from a Serena server", "--session", Session));

        Assert.Contains("wakes the manager", said.GetProperty("memory").GetString());
        var wake = Assert.Single(alerts);
        Assert.StartsWith($"{ManagerWakes.Prefix} Memory alert: freed 3 GB from a Serena server", wake);
        Assert.Contains(task.Id.ToString()[..8], wake);
        // Filed under its own wake reason, not as a usage alert.
        Assert.Equal(WakeReason.MemoryAlert, Assert.Single(alertReasons));
        Assert.True(manager.State.MemoryInvestigations!.Single().Alerted);
        Assert.False(tasks.Board.Tasks.Single().Urgent);

        var again = FromInvestigator(manager, "alert", "and again", "--session", Session);
        Assert.NotEqual(ControlReply.Ok, again.ExitCode);
        Assert.Contains("already sent its memory alert", again.Output);
        Assert.Single(alerts);
    }

    [Fact]
    public void Memory_alert_without_manager_marks_the_task_urgent()
    {
        var manager = Started();
        Investigating(manager);

        var said = Json(FromInvestigator(manager, false, "alert", "a leak", "--session", Session));

        Assert.Contains("marked urgent", said.GetProperty("memory").GetString());
        Assert.Empty(alerts);
        Assert.True(tasks.Board.Tasks.Single().Urgent);
        Assert.True(manager.State.MemoryInvestigations!.Single().Alerted);
    }

    // The folder is checked first: the usage investigator's folder, another folder and no folder are all refused, and the
    // investigation is untouched.
    [Theory]
    [InlineData(UsageDir)]
    [InlineData(@"C:\repos\other")]
    [InlineData(null)]
    public void Memory_alert_refused_from_another_folder(string? folder)
    {
        var manager = Started();
        Investigating(manager);
        string[] words = ["memory", "alert", "boo", "--session", Session];

        var refused = Run(manager, folder is null ? words : [.. ControlArguments.WithCallerFolder(words, folder)]);

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("run from its own folder", refused.Output);
        Assert.Empty(alerts);
        Assert.False(manager.State.MemoryInvestigations!.Single().Alerted);
    }

    // Right folder, wrong session.
    [Fact]
    public void Memory_alert_refused_from_another_session()
    {
        var manager = Started();
        Investigating(manager);

        var refused = FromInvestigator(manager, "alert", "boo", "--session", "bbbbbbbb-0000-0000-0000-000000000000");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("only for Deskbar's memory investigator", refused.Output);
        Assert.Empty(alerts);
    }

    [Fact]
    public void Memory_alert_needs_its_text()
    {
        var manager = Started();
        Investigating(manager);

        var refused = FromInvestigator(manager, "alert", "--session", Session);

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("memory", refused.Output);
        Assert.Empty(alerts);
    }

    [Fact]
    public void Memory_alert_needs_its_session()
    {
        var manager = Started();
        Investigating(manager);

        var refused = FromInvestigator(manager, "alert", "no session given");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Empty(alerts);
    }

    // --- memory stop ---

    [Fact]
    public void Memory_stop_passes_pid_approved_and_session()
    {
        var manager = Started();
        Investigating(manager);

        Assert.Equal("stopped 1234", Json(FromInvestigator(manager, "stop", "1234", "--session", Session)).GetProperty("memory").GetString());
        Json(FromInvestigator(manager, "stop", "--approved", "5678", "--session", Session));
        Json(FromInvestigator(manager, "stop", "91", "--session", Session, "--approved"));

        Assert.Equal([(1234, false, Session), (5678, true, Session), (91, true, Session)], stops);
    }

    // The investigator is resumed with the user's answer after its one alert, so a stop must still be accepted then.
    [Fact]
    public void Memory_stop_is_accepted_after_the_alert()
    {
        var manager = Started();
        Investigating(manager, alerted: true);

        Json(FromInvestigator(manager, "stop", "1234", "--approved", "--session", Session));

        Assert.Single(stops);
    }

    [Theory]
    [InlineData(UsageDir)]
    [InlineData(@"C:\repos\other")]
    [InlineData(null)]
    public void Memory_stop_refused_from_another_folder(string? folder)
    {
        var manager = Started();
        Investigating(manager);
        string[] words = ["memory", "stop", "1234", "--session", Session];

        var refused = Run(manager, folder is null ? words : [.. ControlArguments.WithCallerFolder(words, folder)]);

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("run from its own folder", refused.Output);
        Assert.Empty(stops);
    }

    [Fact]
    public void Memory_stop_refused_from_another_session_or_a_done_investigation()
    {
        var manager = Started();
        var task = Investigating(manager);

        var other = FromInvestigator(manager, "stop", "1234", "--session", "bbbbbbbb-0000-0000-0000-000000000000");
        Assert.Contains("only for Deskbar's memory investigator", other.Output);

        Assert.True(tasks.MarkDone(task.Id).IsSuccess);
        var done = FromInvestigator(manager, "stop", "1234", "--session", Session);
        Assert.Contains("done or closed", done.Output);
        Assert.Empty(stops);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1234 5678")]
    [InlineData("-5")]
    [InlineData("")]
    public void Memory_stop_needs_exactly_one_pid(string pids)
    {
        var manager = Started();
        Investigating(manager);

        var refused = FromInvestigator(manager, ["stop", .. pids.Split(' ', StringSplitOptions.RemoveEmptyEntries), "--session", Session]);

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Empty(stops);
    }

    [Fact]
    public void Memory_stop_needs_its_session()
    {
        var manager = Started();
        Investigating(manager);

        var refused = FromInvestigator(manager, "stop", "1234");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Empty(stops);
    }

    // The two investigators keep separate records: a session that is only in the USAGE list is no memory investigator's,
    // whichever folder it runs from, for stop and alert alike.
    [Fact]
    public void A_usage_investigations_session_is_refused_by_memory_stop_and_alert()
    {
        var manager = Started();
        var task = tasks.AddNote("Usage alarm 12:00: by hand", manager.State.Workspaces.Single(w => w.Name == "Deskbar").Id).Value;
        manager.SetUsageInvestigations([new UsageInvestigation(task.Id, UsageTrip.Manual, now) { Started = true, SessionId = Session }], now);

        var stop = FromInvestigator(manager, "stop", "1234", "--session", Session);
        var alert = FromInvestigator(manager, "alert", "boo", "--session", Session);

        Assert.Contains("only for Deskbar's memory investigator", stop.Output);
        Assert.Contains("only for Deskbar's memory investigator", alert.Output);
        Assert.Empty(stops);
        Assert.Empty(alerts);
        Assert.False(manager.State.UsageInvestigations!.Single().Alerted);
    }

    // The client tags `memory stop` and `memory alert` with its folder, last, and leaves the other memory forms alone.
    [Fact]
    public void Only_stop_and_alert_are_told_the_callers_folder()
    {
        Assert.Equal(["memory", "stop", "1", "--from", @"C:\work"], ControlArguments.WithCallerFolder(["memory", "stop", "1"], @"C:\work"));
        Assert.Equal(["memory", "alert", "x", "--from", @"C:\work"], ControlArguments.WithCallerFolder(["memory", "alert", "x"], @"C:\work"));
        Assert.Equal(["memory", "processes"], ControlArguments.WithCallerFolder(["memory", "processes"], @"C:\work"));
        Assert.Equal(["memory", "investigate", "a note"], ControlArguments.WithCallerFolder(["memory", "investigate", "a note"], @"C:\work"));
    }

    [Fact]
    public void A_memory_alerts_dash_is_read_from_stdin() =>
        Assert.Equal(["memory", "alert", "freed 3 GB\nnamed 2 pids", "--session", Session],
            ControlArguments.WithTextInput(["memory", "alert", "-", "--session", Session], () => "freed 3 GB\nnamed 2 pids\r\n"));

    [Fact]
    public void A_memory_alerts_text_is_traced_as_its_length()
    {
        var traced = ControlArguments.ForTrace(["memory", "alert", "secret finding", "--session", Session]);

        Assert.DoesNotContain("secret", traced);
        Assert.StartsWith("memory alert", traced);
    }

    // --- the settings ---

    [Fact]
    public void The_model_reads_sonnet_until_set()
    {
        var manager = Started();

        Assert.Equal("sonnet", Json(Run(manager, "memory-investigator-model")).GetProperty("memoryInvestigatorModel").GetString());
        Assert.Equal("haiku", Json(Run(manager, "memory-investigator-model", "haiku")).GetProperty("memoryInvestigatorModel").GetString());
        Assert.Equal("haiku", manager.State.MemoryInvestigatorModelInEffect);
    }

    [Fact]
    public void The_days_cap_reads_four_until_set_and_takes_zero()
    {
        var manager = Started();

        Assert.Equal(4, Json(Run(manager, "memory-investigations-per-day")).GetProperty("memoryInvestigationsPerDay").GetInt32());
        Assert.Equal(0, Json(Run(manager, "memory-investigations-per-day", "0")).GetProperty("memoryInvestigationsPerDay").GetInt32());
        Assert.Equal(7, Json(Run(manager, "memory-investigations-per-day", "7")).GetProperty("memoryInvestigationsPerDay").GetInt32());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("many")]
    public void The_days_cap_refuses_what_is_no_count(string bad)
    {
        var manager = Started();

        Assert.NotEqual(ControlReply.Ok, Run(manager, "memory-investigations-per-day", bad).ExitCode);
        Assert.Equal(4, manager.State.MemoryInvestigationsPerDayInEffect);
    }

    // --- help ---

    // Every verb dispatched above has its line in ControlUsage, which is what `deskbar.cmd help` and every refusal print.
    [Fact]
    public void Every_memory_verb_is_in_ControlUsage()
    {
        var memory = ControlUsage.LineFor("memory");

        Assert.Contains("memory investigate", memory);
        Assert.Contains("memory processes", memory);
        Assert.Contains("memory stop <pid> [--approved] --session <session>", memory);
        Assert.Contains("memory alert <text>|- --session <session>", memory);
        Assert.Contains("memory-investigator-model", ControlUsage.LineFor("memory-investigator-model"));
        Assert.Contains("memory-investigations-per-day", ControlUsage.LineFor("memory-investigations-per-day"));
    }

    // --- the investigator's SessionStart ---

    [Fact]
    public void Memory_investigator_SessionStart_gets_its_own_line()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", manager.State.Workspaces.Single(w => w.Name == "Deskbar").Id);

        var reply = Run(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", MemoryDir,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\State\\memory-investigator","hook_event_name":"SessionStart","source":"startup"}""");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains(MemoryInvestigator.SessionStartLine(Session), reply.Output);
        Assert.DoesNotContain("Fix the strip", reply.Output);
        Assert.DoesNotContain("task join", reply.Output);
    }

    // The usage investigator keeps its own line: the two folders are told apart.
    [Fact]
    public void Usage_investigator_SessionStart_is_unchanged()
    {
        var reply = Run(Started(), "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", UsageDir,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\State\\usage-investigator","hook_event_name":"SessionStart","source":"startup"}""");

        Assert.Contains(UsageInvestigator.SessionStartLine(Session), reply.Output);
        Assert.DoesNotContain("memory investigator", reply.Output);
    }
}
