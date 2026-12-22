using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// `claude-permission` (a permission hook registering its question) and `claude-permissions on|off` (the setting). Hard
// properties held here: no pipe command can answer a question; every case that is not a question Deskbar shows answers
// nothing (the terminal dialog), never allow; traces never hold the question's content.
public sealed class RemoteControlPermissionTests : IDisposable
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly string box = Path.Combine(Path.GetTempPath(), "deskbar-perm-rc-" + Guid.NewGuid().ToString("N"));
    readonly TaskService tasks = new(new MemoryTaskStore(), () => new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
    readonly PermissionDesk desk;

    const string Session = "abcdef12-3456-7890";
    const string Job = @"C:\Users\x\.claude\jobs\abcdef12";
    const string Repo = @"C:\repos\proj1";
    const string Secret = "SECRET-rm-rf-build";

    public RemoteControlPermissionTests() => desk = new PermissionDesk(box, () => new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(box)) Directory.Delete(box, true);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // Everything on: sessions keep tasks, the permission setting, the Inbox look, and a task for the session. A null
    // `inbox` saves no panel state at all, a profile that never touched the panel (on the Inbox, the default since task
    // 43a11881).
    WorkspaceManager Ready(bool permissions = true, bool? inbox = true, bool task = true)
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        Assert.True(manager.SetClaudePermissions(permissions).IsSuccess);
        if (inbox is { } on) manager.SaveTasksPanel(TasksPanelState.Default with { Inbox = on });
        if (task) Assert.True(tasks.Create("Ship it", Maybe<Guid>.None, tasks.NewSession(Session, Repo)).IsSuccess);
        return manager;
    }

    RemoteControl Control(WorkspaceManager manager, bool withDesk = true) =>
        new(manager, tasks: tasks, permissions: withDesk ? desk : null);

    // The manager session's folder (ManagerSession.FolderIn), which the control knows through its task sessions.
    const string ManagerDir = @"C:\State\manager";
    const string ManagerSessionId = "99998888-7777-6666";
    // A background session's job folder names it (ClaudeHookEvent.OwnJob); otherwise the hook reads as headless.
    const string ManagerJob = @"C:\Users\x\.claude\jobs\99998888";

    RemoteControl ManagerAware(WorkspaceManager manager) =>
        new(manager, tasks: tasks, permissions: desk,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                ManagerFolder = ManagerDir,
            });

    static string Hook(string tool = "Bash", string session = Session, string hookEvent = "PermissionRequest") =>
        $$$"""{"session_id":"{{{session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"default","hook_event_name":"{{{hookEvent}}}","tool_name":"{{{tool}}}","tool_input":{"command":"{{{Secret}}}","description":"d"}}""";

    string Slot(string name = "req-1-2")
    {
        Directory.CreateDirectory(Path.Combine(box, name));
        return name;
    }

    // The call as the script makes it for a background session: its job folder names the session.
    static string[] Call(string slot, string json, string job = Job, string attended = "0") =>
        ["claude-permission", "--entry", "cli", "--attended", attended, "--job", job, "--from", Repo, "--slot", slot, "--json", json];

    ControlReply Registered(WorkspaceManager manager, string[] call, bool withDesk = true) => Control(manager, withDesk).Execute(call);

    // The review of task 43a11881: the hook asked `{ TasksPanel.Inbox: true }`, so a profile with no panel state, which
    // is on the Inbox by default, never got a card. AppState.TasksInbox reads it as the Inbox.
    [Fact]
    public void A_profile_that_never_touched_the_panel_gets_the_card()
    {
        var manager = Ready(inbox: null);
        Assert.Null(manager.State.TasksPanel);

        var reply = Registered(manager, Call(Slot(), Hook()));

        Assert.Matches("^[0-9a-f]{32}\r\n$", reply.Output);
        Assert.Single(desk.Of(Session));
    }

    [Fact]
    public void A_background_sessions_question_is_held_and_the_reply_is_its_code_alone()
    {
        var reply = Registered(Ready(), Call(Slot(), Hook()));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Matches("^[0-9a-f]{32}\r\n$", reply.Output);
        var held = desk.Of(Session).Single();
        Assert.Equal("req-1-2", held.Slot);
        Assert.Equal(Secret, held.Request.Fields[0].Value);
    }

    // A SESSION IN A TERMINAL OR IN VS CODE GETS THE CARD TOO (task 6306d261, Petre: "Yes, all sessions"): no job folder,
    // attended. `claude agents` does not list it, so its question is not judged by that list (Listed false) but by where
    // its transcript stood when it asked (Mark), and leaves the page once the transcript goes on.
    [Theory]
    [InlineData("cli")]
    [InlineData("claude-vscode")]
    public void A_terminal_or_vs_code_sessions_question_is_held_and_watched_through_its_transcript(string entry)
    {
        var transcript = Path.Combine(box, "session.jsonl");
        Directory.CreateDirectory(box);
        File.WriteAllText(transcript, "{\"type\":\"user\"}\n");
        var json = Hook().Replace("\"transcript_path\":\"t\"", "\"transcript_path\":" + System.Text.Json.JsonSerializer.Serialize(transcript));

        var reply = Registered(Ready(), ["claude-permission", "--entry", entry, "--attended", "1", "--from", Repo, "--slot", Slot(), "--json", json]);

        Assert.Matches("^[0-9a-f]{32}\r\n$", reply.Output);
        var held = desk.Of(Session).Single();
        Assert.False(held.Listed);
        Assert.Equal(new TranscriptMark(transcript, new FileInfo(transcript).Length), held.Mark);

        // Answered in the session's own dialog: the tool's lines land in the transcript, and the question goes.
        File.AppendAllText(transcript, "{\"type\":\"assistant\"}\n");
        Assert.True(desk.Settle());
        Assert.Empty(desk.All);
    }

    // A background session's question is judged by the session list. Here its transcript is not there, so it carries no mark
    // (Of_a_background_sessions_two_cards_the_answered_one_goes has one that is).
    [Fact]
    public void A_background_sessions_question_is_listed_and_carries_no_mark()
    {
        Registered(Ready(), Call(Slot(), Hook()));

        var held = desk.Of(Session).Single();
        Assert.True(held.Listed);
        Assert.Null(held.Mark);
    }

    // A WELL-FORMED AskUserQuestion IS NOW A QUESTION DESKBAR SHOWS (task c047d0a0, on purpose: it used to answer nothing):
    // the reply is the code and the word "dialog", which tells the script to print the dialog's answer file. Hook()'s own
    // tool_input is a Bash command, so the dialog's is built here.
    static string DialogHook(string input = """{"questions":[{"question":"Pick a colour","header":"Colour","options":[{"label":"Red","description":"warm"},{"label":"Blue","description":"cool"}],"multiSelect":false}]}""") =>
        $$$"""{"session_id":"{{{Session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"default","hook_event_name":"PermissionRequest","tool_name":"AskUserQuestion","tool_input":{{{input}}}}""";

    // ExitPlanMode as Claude Code 2.1.332 sends it (PlanAsk's header): the plan's markdown and the file it came from.
    const string PlanInput = """{"plan":"# Fix the bar\n\n1. Do it","planFilePath":"C:\\Users\\x\\.claude\\plans\\fix-the-bar.md"}""";

    static string PlanHook(string input = PlanInput) =>
        $$$"""{"session_id":"{{{Session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"plan","hook_event_name":"PermissionRequest","tool_name":"ExitPlanMode","tool_input":{{{input}}}}""";

    // A WELL-FORMED PLAN IS A QUESTION DESKBAR SHOWS TOO (task 8dbbaa0b, on purpose: it used to answer nothing). It is told
    // as a dialog is, "<code> dialog", and answered from the plan card (PlanAsk).
    [Fact]
    public void A_well_formed_plan_is_held_and_the_reply_is_its_code_and_dialog()
    {
        var reply = Registered(Ready(), Call(Slot(), PlanHook()));

        Assert.Matches("^[0-9a-f]{32} dialog\r\n$", reply.Output);
        var held = desk.Of(Session).Single();
        Assert.True(held.Request.IsPlan);
        Assert.True(PlanAsk.Of(held.Request).HasValue);
        Assert.Equal("req-1-2", held.Slot);
    }

    // The reply's code is the one the answer file names, and what the script then fetches is the plan's answer line.
    [Fact]
    public void The_plan_replys_code_is_the_one_the_answer_file_names_and_fetches_the_line()
    {
        var reply = Registered(Ready(), Call(Slot(), PlanHook()));
        var code = reply.Output.Split(' ')[0];

        Assert.True(desk.AnswerPlan("req-1-2", PlanDecision.Approve).IsSuccess);

        Assert.Equal($"{code} dialog\n", File.ReadAllText(Path.Combine(box, "req-1-2", PermissionDesk.AnswerFile)));
        var line = desk.Fetch("req-1-2", code).Value;
        Assert.Equal("allow", (string)System.Text.Json.Nodes.JsonNode.Parse(line)!["hookSpecificOutput"]!["decision"]!["behavior"]!);
    }

    // While the plan's card is on show, the plan's Notification still places the task's question (a plan is a decision,
    // unlike a tool permission), worded as approving it from the card (SessionPrompt.PlanOnCardLead).
    [Fact]
    public void A_plan_on_its_card_still_places_its_question_worded_for_the_card()
    {
        var manager = Ready();
        var control = Control(manager);
        string[] hook(string json) => ["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo, "--json", json];
        // The hook that notes the plan's detail, then the card, then the prompt's Notification.
        control.Execute(hook(PlanHook()));
        Assert.Matches(" dialog\r\n$", control.Execute(Call(Slot(), PlanHook())).Output);
        var notified = $$$"""{"session_id":"{{{Session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","hook_event_name":"Notification","message":"Claude Code needs your approval for the plan","notification_type":"permission_prompt"}""";

        control.Execute(hook(notified));

        Assert.StartsWith(SessionPrompt.PlanOnCardLead, tasks.Board.TaskOf(Session).Value.Question.Value);
    }

    [Fact]
    public void A_well_formed_dialog_is_held_and_the_reply_is_its_code_and_dialog()
    {
        var reply = Registered(Ready(), Call(Slot(), DialogHook()));

        Assert.Matches("^[0-9a-f]{32} dialog\r\n$", reply.Output);
        var held = desk.Of(Session).Single();
        Assert.True(held.Request.IsAskUserQuestion);
        Assert.True(DialogAsk.Of(held.Request).HasValue);
        Assert.Equal("req-1-2", held.Slot);
    }

    // The hook's reply and the answer file agree: answering the dialog from the desk is what the script then prints.
    [Fact]
    public void The_dialog_replys_code_is_the_one_the_answer_file_names()
    {
        var reply = Registered(Ready(), Call(Slot(), DialogHook()));
        var code = reply.Output.Split(' ')[0];

        Assert.True(desk.AnswerDialog("req-1-2", new Dictionary<string, string> { ["Pick a colour"] = "Blue" }).IsSuccess);

        Assert.Equal($"{code} dialog\n", File.ReadAllText(Path.Combine(box, "req-1-2", PermissionDesk.AnswerFile)));
    }

    [Theory]
    [InlineData("""{"questions":[]}""")]
    [InlineData("""{"questions":[{"question":"Q?","options":[]}]}""")]
    [InlineData("""{"questions":[{"question":"Q?","options":[{"label":"a"}]},{"question":"Q?","options":[{"label":"b"}]}]}""")]
    [InlineData("""{"command":"x"}""")]
    public void A_malformed_dialog_answers_nothing(string input)
    {
        Assert.Equal("", Registered(Ready(), Call(Slot(), DialogHook(input))).Output);
        Assert.Empty(desk.All);
    }

    // THE FETCH (`claude-permission --fetch --slot <s> --json <code>`): the script's last step for a dialog. The reply is
    // the line the user's Send left, once, for the right code; every other call is Quiet.
    static string[] FetchCall(string slot, string code) => ["claude-permission", "--fetch", "--slot", slot, "--json", code];

    (WorkspaceManager Manager, string Code, string Line) AnsweredDialog()
    {
        var manager = Ready();
        var code = Registered(manager, Call(Slot(), DialogHook())).Output.Split(' ')[0];
        var colours = new Dictionary<string, string> { ["Pick a colour"] = "Blue" };
        Assert.True(desk.AnswerDialog("req-1-2", colours).IsSuccess);
        return (manager, code, DialogAsk.Parse(DialogInputOf(DialogHook())).Value.AnswerLine(colours).Value);
    }

    // The tool_input of DialogHook(), for the line the desk should hand over.
    static string DialogInputOf(string hook) =>
        System.Text.Json.JsonDocument.Parse(hook).RootElement.GetProperty("tool_input").GetRawText();

    [Fact]
    public void The_fetch_replies_the_line_and_crlf_once_for_the_right_code()
    {
        var (manager, code, line) = AnsweredDialog();

        var first = Registered(manager, FetchCall("req-1-2", code));
        var second = Registered(manager, FetchCall("req-1-2", code));

        Assert.Equal(line + "\r\n", first.Output);
        Assert.Equal((ControlReply.Ok, ""), (second.ExitCode, second.Output));
    }

    [Theory]
    [InlineData("wrong code")]
    [InlineData("not hex")]
    [InlineData("unknown slot")]
    [InlineData("no slot")]
    [InlineData("no desk")]
    [InlineData("no json")]
    public void The_fetch_is_quiet_otherwise(string why)
    {
        var (manager, code, _) = AnsweredDialog();
        string[] call = why switch
        {
            "wrong code" => FetchCall("req-1-2", "fedcba9876543210fedcba9876543210"),
            "not hex" => FetchCall("req-1-2", "zz"),
            "unknown slot" => FetchCall("req-9-9", code),
            "no slot" => ["claude-permission", "--fetch", "--json", code],
            "no json" => ["claude-permission", "--fetch", "--slot", "req-1-2"],
            _ => FetchCall("req-1-2", code),
        };

        var reply = Registered(manager, call, withDesk: why != "no desk");

        Assert.Equal("", reply.Output);
    }

    // A fetch sent to a question nobody answered (a plain permission card) hands over nothing.
    [Fact]
    public void The_fetch_of_an_unanswered_question_is_quiet()
    {
        var manager = Ready();
        var code = Registered(manager, Call(Slot(), DialogHook())).Output.Split(' ')[0];

        Assert.Equal("", Registered(manager, FetchCall("req-1-2", code)).Output);
    }

    [Fact]
    public void ParseClaudeHook_reads_the_valueless_fetch_option()
    {
        var fetch = ControlArguments.ParseClaudeHook(["--fetch", "--slot", "req-1-2", "--json", "abc"]).Value;
        var plain = ControlArguments.ParseClaudeHook(["--slot", "req-1-2", "--json", "abc"]).Value;

        Assert.True(fetch.Fetch);
        Assert.Equal(("req-1-2", "abc"), (fetch.Slot, fetch.Json));
        Assert.False(plain.Fetch);
        // In any position, and not a flag that takes a value.
        Assert.True(ControlArguments.ParseClaudeHook(["--slot", "req-1-2", "--json", "abc", "--fetch"]).Value.Fetch);
    }

    // Every case that is not a question Deskbar can show answers NOTHING: the script then prints nothing, and the terminal
    // dialog stays. Never an allow, never a code.
    public static TheoryData<string> Refusals =>
    [
        "setting off", "inbox off", "no task", "no desk", "headless", "ask dialog", "plan dialog", "plan blank", "plan empty", "plan not text", "plan not an object",
        "not a permission hook", "no slot", "bad slot", "slot already held", "bad json",
    ];

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Every_other_case_answers_nothing(string why)
    {
        var slot = Slot();
        var manager = Ready(permissions: why != "setting off", inbox: why != "inbox off", task: why != "no task");
        if (why == "slot already held") Registered(manager, Call(slot, Hook()));
        string[] call = why switch
        {
            "headless" => ["claude-permission", "--entry", "sdk-cli", "--attended", "0", "--from", Repo, "--slot", slot, "--json", Hook()],
            // Hook()'s tool_input is a Bash command, not the questions: a malformed AskUserQuestion stays in the terminal.
            "ask dialog" => Call(slot, Hook("AskUserQuestion")),
            // Hook()'s tool_input is a Bash command, which holds no plan: an ExitPlanMode with no plan to show stays in the
            // terminal, as does one whose plan is empty, blank or not text, or whose input is not an object (PlanAsk).
            "plan dialog" => Call(slot, Hook("ExitPlanMode")),
            "plan blank" => Call(slot, PlanHook("""{"plan":"  \n ","planFilePath":"p.md"}""")),
            "plan empty" => Call(slot, PlanHook("""{"plan":""}""")),
            "plan not text" => Call(slot, PlanHook("""{"plan":7}""")),
            "plan not an object" => Call(slot, PlanHook("\"a plan\"")),
            "not a permission hook" => Call(slot, Hook(hookEvent: "PreToolUse")),
            "no slot" => ["claude-permission", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo, "--json", Hook()],
            "bad slot" => Call(@"..\..\x", Hook()),
            "bad json" => Call(slot, "{not json"),
            _ => Call(slot, Hook()),
        };

        var reply = Registered(manager, call, withDesk: why != "no desk");

        Assert.Equal("", reply.Output);
        // A second call on a slot already held (another process of the user replaying it) cannot take it over: the
        // session's newer request takes the held one off first (one card per asker), and the slot is gone with it, so
        // both hooks end in the terminal. Nothing is ever held for the replay.
        Assert.Empty(desk.All);
    }

    // ONE CARD PER SESSION (the review's L5): a newer PermissionRequest from the session takes its older card off, even
    // when the newer one is not shown (here Claude Code's own AskUserQuestion dialog): the session no longer waits on the
    // old question, so its slot goes and a click on the old card writes nothing.
    [Theory]
    [InlineData("Bash")]
    [InlineData("AskUserQuestion")]
    public void A_newer_request_of_the_session_takes_its_older_card_off(string tool)
    {
        var manager = Ready();
        var old = Slot("req-1-1");
        Assert.NotEqual("", Registered(manager, Call(old, Hook())).Output);

        var reply = Registered(manager, Call(Slot("req-2-2"), Hook(tool)));

        Assert.False(Directory.Exists(Path.Combine(box, old)));
        Assert.True(desk.Answer(old, PermissionDecision.Allow).IsFailure);
        Assert.Equal(tool == "Bash" ? "req-2-2" : null, desk.Of(Session).SingleOrDefault()?.Slot);
        Assert.Equal(tool == "Bash", reply.Output.Length > 0);
    }

    // Review focus 3 of task b310a649: while the card shows the session's permission prompt, the prompt's Notification
    // six seconds later puts no second question on the task (RemoteControl.PromptAsked).
    [Fact]
    public void A_card_on_show_adds_no_dialog_question()
    {
        var manager = Ready();
        Assert.NotEqual("", Registered(manager, Call(Slot(), Hook())).Output);
        var notified = $$$"""{"session_id":"{{{Session}}}","transcript_path":"t","cwd":"C:\repos\proj1","hook_event_name":"Notification","message":"Claude needs your permission","notification_type":"permission_prompt"}""";

        Control(manager).Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo, "--json", notified]);

        Assert.True(tasks.Board.TaskOf(Session).Value.Question.HasNoValue);
    }

    // TASK 1e8c8b98: the manager has no task, yet its question goes on a card, on the manager's page. It is held as the
    // manager's (Pending.Manager), so no task's page draws it, and only the manager's page does (PermissionDesk.OfManager).
    [Fact]
    public void The_managers_question_is_held_for_the_managers_page()
    {
        var manager = Ready(task: false);
        var call = Call(Slot(), Hook(session: ManagerSessionId), job: ManagerJob).ToArray();
        call[Array.IndexOf(call, "--from") + 1] = ManagerDir;

        var reply = ManagerAware(manager).Execute(call);

        Assert.Matches("^[0-9a-f]{32}\r\n$", reply.Output);
        var held = Assert.Single(desk.OfManager);
        Assert.Equal(ManagerSessionId, held.Request.SessionId);
        Assert.True(held.Manager);
    }

    // A task's session is not the manager's, even with a control that knows the manager's folder.
    [Fact]
    public void A_tasks_question_is_not_the_managers()
    {
        var manager = Ready();

        Assert.NotEqual("", ManagerAware(manager).Execute(Call(Slot(), Hook())).Output);

        Assert.Empty(desk.OfManager);
        Assert.False(Assert.Single(desk.All).Manager);
    }

    // Task 01e576f8: the manager runs in auto mode, so its question takes "switch to auto mode" like any session's (task
    // 1e8c8b98 had refused it). The answer file carries the auto word and the question leaves the manager's page.
    [Fact]
    public void The_managers_question_takes_auto_mode()
    {
        var manager = Ready(task: false);
        var slot = Slot();
        var call = Call(slot, Hook(session: ManagerSessionId), job: ManagerJob).ToArray();
        call[Array.IndexOf(call, "--from") + 1] = ManagerDir;
        Assert.NotEqual("", ManagerAware(manager).Execute(call).Output);

        Assert.True(desk.Answer(slot, PermissionDecision.AllowAuto).IsSuccess);
        Assert.Empty(desk.OfManager);
        Assert.EndsWith(" auto\n", File.ReadAllText(Path.Combine(box, slot, PermissionDesk.AnswerFile)));
    }

    // The task closed: its session has no open task, so the question stays in the terminal.
    [Fact]
    public void A_closed_task_answers_nothing()
    {
        var manager = Ready();
        var task = tasks.Board.TaskOf(Session).Value;
        // Past "Claude is still working on it": the session is live on the task.
        Assert.True(tasks.Close(task.Id, stoppingClaude: true).IsSuccess);

        Assert.Equal("", Registered(manager, Call(Slot(), Hook())).Output);
    }

    [Fact]
    public void The_setting_needs_the_task_hooks()
    {
        var manager = Ready();
        Assert.True(manager.SetClaudeTasks(false).IsSuccess);

        Assert.False(manager.State.ClaudePermissionsInEffect);
        Assert.Equal("", Registered(manager, Call(Slot(), Hook())).Output);
    }

    // THE HARD PROPERTY: no pipe command answers a question. Every verb the pipe knows is tried with the shapes an
    // answer could take (the slot, the code, a word), and the slot never gets an answer file; the question stays on show
    // and a click still answers it.
    [Fact]
    public void No_pipe_command_can_answer_a_question()
    {
        var manager = Ready();
        var slot = Slot();
        var code = Registered(manager, Call(slot, Hook())).Output.Trim();
        var control = Control(manager);
        var shapes = new[]
        {
            Array.Empty<string>(), [slot], [code], [slot, "allow"], [code, "allow"], [slot, code, "allow"], ["allow", slot],
            [slot, "edits"], ["--slot", slot, "allow"], ["answer", slot, "allow"], ["allow", "--slot", slot, "--code", code],
        };

        foreach (var verb in ControlUsage.All.Select(c => c.Verb).Distinct().Append("permission").Append("allow").Append("answer"))
            foreach (var shape in shapes)
                control.Execute([verb, .. shape]);

        Assert.False(File.Exists(Path.Combine(box, slot, PermissionDesk.AnswerFile)));
        Assert.Equal(slot, desk.All.Single().Slot);
        Assert.True(desk.Answer(slot, PermissionDecision.Deny).IsSuccess);
    }

    // The terminal answered while the card was on show: the session's next event (its turn ending, a new prompt, its end)
    // takes the question off and deletes the slot, so the hook script ends without a word. The permission prompt's own
    // Notification, sent while it still waits, does not.
    [Theory]
    [InlineData("Stop", true)]
    [InlineData("UserPromptSubmit", true)]
    [InlineData("SessionEnd", true)]
    [InlineData("Notification", false)]
    public void The_sessions_next_event_takes_its_question_off(string hookEvent, bool settles)
    {
        var manager = Ready();
        var slot = Slot();
        Registered(manager, Call(slot, Hook()));

        Control(manager).Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"{{hookEvent}}"}"""]);

        Assert.Equal(!settles, desk.Asks(Session));
        Assert.Equal(!settles, Directory.Exists(Path.Combine(box, slot)));
    }

    // Deskbar task 9c9dcdb0: a resumed session's process is not the one that asked, and it never asks the old question
    // again, so its card goes. A compact does not end a dialog (a background subagent's can still wait), and the other
    // sources start a session id with no questions, so they leave it.
    [Theory]
    [InlineData("resume", true)]
    [InlineData("compact", false)]
    [InlineData("startup", false)]
    public void A_resumed_session_takes_its_old_question_off(string source, bool settles)
    {
        var manager = Ready();
        var slot = Slot();
        Registered(manager, Call(slot, Hook()));

        Control(manager).Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"SessionStart","source":"{{source}}"}"""]);

        Assert.Equal(!settles, desk.Asks(Session));
        Assert.Equal(!settles, Directory.Exists(Path.Combine(box, slot)));
    }

    // A headless `claude -p --resume <id>` can run beside a live process of the same session whose dialog still waits, so
    // its SessionStart leaves the card (the review of Deskbar task 9c9dcdb0).
    [Fact]
    public void A_headless_resume_leaves_the_card()
    {
        var manager = Ready();
        var slot = Slot();
        Registered(manager, Call(slot, Hook()));

        Control(manager).Execute(["claude-hook", "--entry", "sdk-cli", "--attended", "0", "--job", "", "--from", Repo,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"SessionStart","source":"resume"}"""]);

        Assert.True(desk.Asks(Session));
        Assert.True(Directory.Exists(Path.Combine(box, slot)));
    }

    // Deskbar task 72929f75: a prompt that is not the user typing (a subagent's hand-back queued while the permission prompt
    // waits, a background job's notice, a subagent's own prompt hook under the session's id) does not mean the prompt was
    // answered, so the card stays. It used to come off on every UserPromptSubmit.
    [Theory]
    [InlineData(",\"prompt\":\"<agent-message from=\\\"ad1408d297de9c093\\\">\\n[Subagent hand-back] done\\n</agent-message>\"")]
    [InlineData(",\"prompt\":\"<task-notification>\\n<task-id>x</task-id>\\n</task-notification>\"")]
    [InlineData(",\"prompt\":\"look at the tray\",\"agent_id\":\"ad1408d297de9c093\"")]
    public void A_prompt_the_user_did_not_type_leaves_the_card(string extra)
    {
        var manager = Ready();
        var slot = Slot();
        Registered(manager, Call(slot, Hook()));

        Control(manager).Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"UserPromptSubmit"{{extra}}}"""]);

        Assert.True(desk.Asks(Session));
        Assert.True(Directory.Exists(Path.Combine(box, slot)));
    }

    // The user's own words still take it off: they typed to the session, so its prompt is no longer waiting.
    [Fact]
    public void The_users_prompt_takes_the_card_off()
    {
        var manager = Ready();
        var slot = Slot();
        Registered(manager, Call(slot, Hook()));

        Control(manager).Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"UserPromptSubmit","prompt":"carry on"}"""]);

        Assert.False(desk.Asks(Session));
    }

    // --- a session whose agents ask at the same time (Deskbar task b6865c5d) ------------------------------------------
    // Measured on 2026-12-22 with Claude Code 2.1.355, in a terminal and in a background session: the main thread's Stop
    // came within half a second of an agent's PermissionRequest while the agent's dialog still waited, and a second agent
    // asked while the first one's dialog was up.

    // The session's transcript, and the file an agent of it writes to.
    string Transcript => Path.Combine(box, "talk.jsonl");

    string AgentFile(string agent) => Path.Combine(box, "talk", "subagents", $"agent-{agent}.jsonl");

    // A question of the main thread (no agent) or of an agent, whose transcripts exist, registered under its own slot.
    void Asks(WorkspaceManager manager, string slot, string? agent = null, bool background = false, bool agentFile = true, string tool = "Bash")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AgentFile("x"))!);
        if (!File.Exists(Transcript)) File.WriteAllText(Transcript, "{\"type\":\"user\"}\n");
        // The agent's file as it stands when the hook runs: one message with two calls, the asking one and a Read.
        if (agent is not null && agentFile) File.WriteAllText(AgentFile(agent),
            $$$"""{"type":"assistant","message":{"id":"m1","content":[{"type":"tool_use","id":"read","name":"Read","input":{"file_path":"x"}},{"type":"tool_use","id":"ask","name":"{{{tool}}}","input":{"description":"d","command":"{{{Secret}}}"}}]}}""" + "\n");
        var json = Hook(tool).Replace("\"transcript_path\":\"t\"",
            "\"transcript_path\":" + System.Text.Json.JsonSerializer.Serialize(Transcript) + (agent is null ? "" : $",\"agent_id\":\"{agent}\""));
        Assert.Matches("^[0-9a-f]{32}\r\n$", Registered(manager, background
            ? Call(Slot(slot), json)
            : ["claude-permission", "--entry", "cli", "--attended", "1", "--from", Repo, "--slot", Slot(slot), "--json", json]).Output);
    }

    // A call's result in the agent's file: "ask" is the asking call's.
    void Returned(string agent, string call) => File.AppendAllText(AgentFile(agent),
        $$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{call}}}","content":"x"}]}}""" + "\n");

    void Hears(WorkspaceManager manager, string hookEvent, string extra = "") =>
        Control(manager).Execute(["claude-hook", "--entry", "cli", "--attended", "1", "--from", Repo,
            "--json", $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"{{hookEvent}}"{{extra}}}"""]);

    IEnumerable<string> Shown => desk.All.Select(p => p.Slot);

    // The main thread's turn says nothing of an agent's dialog: its card stays and its own transcript settles it.
    [Theory]
    [InlineData("Stop", "", false)]
    [InlineData("Stop", "", true)]
    [InlineData("Interrupt", "", false)]
    [InlineData("UserPromptSubmit", ",\"prompt\":\"carry on\"", false)]
    public void The_main_threads_turn_leaves_an_agents_waiting_card(string hookEvent, string extra, bool background)
    {
        var manager = Ready();
        Asks(manager, "req-1-1", background: background);
        Asks(manager, "req-2-2", "a1", background);

        Hears(manager, hookEvent, extra);

        Assert.Equal(["req-2-2"], Shown);
        Assert.True(Directory.Exists(Path.Combine(box, "req-2-2")));
    }

    // With no file of its own to watch, an agent's card would have nothing to take it off, so the Stop still does.
    [Fact]
    public void A_stop_takes_an_agents_card_that_nothing_watches()
    {
        var manager = Ready();
        Asks(manager, "req-1-1", "a1", agentFile: false);

        Hears(manager, "Stop");

        Assert.Empty(Shown);
    }

    // A background session's card is watched by the session list too, so there the Stop leaves it.
    [Fact]
    public void A_stop_leaves_a_background_agents_card_that_only_the_list_watches()
    {
        var manager = Ready();
        Asks(manager, "req-1-1", "a1", background: true, agentFile: false);

        Hears(manager, "Stop");

        Assert.Equal(["req-1-1"], Shown);
    }

    // The process that asked is gone, its agents with it.
    [Theory]
    [InlineData("SessionEnd", "")]
    [InlineData("SessionStart", ",\"source\":\"resume\"")]
    public void The_sessions_end_takes_its_agents_cards_too(string hookEvent, string extra)
    {
        var manager = Ready();
        Asks(manager, "req-1-1", "a1");

        Hears(manager, hookEvent, extra);

        Assert.Empty(Shown);
    }

    // Each asker has one card: a newer question replaces the older one of the same agent (or of the main thread) only.
    [Fact]
    public void A_newer_question_replaces_only_its_own_askers_card()
    {
        var manager = Ready();
        Asks(manager, "req-1-1");
        Asks(manager, "req-2-2", "a1");
        Asks(manager, "req-3-3", "a2");
        Assert.Equal(["req-1-1", "req-2-2", "req-3-3"], Shown);

        Asks(manager, "req-4-4", "a1");
        Assert.Equal(["req-1-1", "req-3-3", "req-4-4"], Shown);

        Asks(manager, "req-5-5");
        Assert.Equal(["req-3-3", "req-4-4", "req-5-5"], Shown);
    }

    // `claude agents` says "blocked" for as long as any dialog of a background session waits, so the list cannot say
    // which was answered: the agents' own transcripts do, the last card's too. The result of another call of the same message
    // is no answer.
    [Fact]
    public void Of_a_background_sessions_two_cards_the_answered_one_goes()
    {
        var manager = Ready();
        Asks(manager, "req-1-1", "a1", background: true);
        Asks(manager, "req-2-2", "a2", background: true);
        Assert.False(desk.Settle());

        Returned("a1", "read");
        Assert.False(desk.Settle());
        Returned("a1", "ask");
        Assert.True(desk.Settle());
        Assert.Equal(["req-2-2"], Shown);

        Returned("a2", "read");
        Assert.False(desk.Settle());
        Returned("a2", "ask");
        Assert.True(desk.Settle());
        Assert.Empty(Shown);
    }

    // An agent's card beside the main thread's plan does not keep the plan's question off the task.
    [Fact]
    public void A_plan_places_its_question_beside_an_agents_card()
    {
        var manager = Ready();
        Asks(manager, "req-1-1", "a1");
        var call = Call(Slot("req-2-2"), PlanHook());
        Control(manager).Execute(call);
        Assert.Equal(["req-1-1", "req-2-2"], Shown);

        // One control for both hooks: it holds the plan's noted detail.
        var control = Control(manager);
        control.Execute(["claude-hook", "--entry", "cli", "--attended", "1", "--from", Repo, "--json", PlanHook()]);
        control.Execute(["claude-hook", "--entry", "cli", "--attended", "1", "--from", Repo, "--json",
            $$"""{"session_id":"{{Session}}","cwd":"C:\\repos\\proj1","hook_event_name":"Notification","message":"Claude Code needs your approval for the plan","notification_type":"permission_prompt"}"""]);

        Assert.StartsWith(SessionPrompt.PlanOnCardLead, tasks.Board.TaskOf(Session).Value.Question.GetValueOrDefault(""));
    }

    // A restart puts back every asker's card, not the session's newest only.
    [Fact]
    public void A_restart_keeps_the_cards_of_a_sessions_agents()
    {
        var manager = Ready();
        Asks(manager, "req-1-1", "a1");
        Asks(manager, "req-2-2", "a2");

        var next = new PermissionDesk(box, () => new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(2, next.Resume(desk.HandOver()));
        Assert.Equal(["req-1-1", "req-2-2"], next.All.Select(p => p.Slot).Order());
        Assert.All(next.All, p => Assert.Equal("ask", p.Mark!.Call.Value));
    }

    [Fact]
    public void A_registration_never_prints_an_answer()
    {
        var output = Registered(Ready(), Call(Slot(), Hook())).Output;

        Assert.DoesNotContain("allow", output);
        Assert.DoesNotContain("hookSpecificOutput", output);
    }

    // The app's trace line for a `ctl` call is ControlArguments.ForTrace: the event, the session and a length.
    [Fact]
    public void The_trace_never_holds_the_questions_content()
    {
        var line = ControlArguments.ForTrace(Call("req-1-2", Hook()));

        Assert.DoesNotContain(Secret, line);
        Assert.DoesNotContain("command", line);
        Assert.Contains("PermissionRequest", line);
        Assert.True(ControlArguments.IsClaudeHook(Call("req-1-2", Hook())));
    }

    [Fact]
    public void The_slot_option_is_read_and_an_older_copy_would_skip_it()
    {
        Assert.Equal("req-7-8", ControlArguments.ParseClaudeHook(["--slot", "req-7-8", "--json", "{}"]).Value.Slot);
        Assert.Equal("{}", ControlArguments.ParseClaudeHook(["--slot", "req-7-8", "--json", "{}"]).Value.Json);
    }

    // The client adds the caller's folder to the hook verbs, this one too.
    [Fact]
    public void The_client_adds_the_callers_folder() =>
        Assert.Equal(new[] { "claude-permission", "--from", @"C:\here" }, ControlArguments.WithCallerFolder(["claude-permission"], @"C:\here"));

    [Fact]
    public void The_setting_is_off_by_default_and_has_its_twin()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        Assert.False(manager.State.ClaudePermissions);
        Assert.False(AppState.Empty.ClaudePermissions);

        Assert.Equal(ControlReply.Ok, Control(manager).Execute(["claude-permissions", "on"]).ExitCode);
        Assert.True(manager.State.ClaudePermissions);
        Assert.Contains("\"claudePermissions\": \"on\"", Control(manager).Execute(["claude-permissions", "on"]).Output);
        Assert.Equal(ControlReply.Ok, Control(manager).Execute(["claude-permissions", "off"]).ExitCode);
        Assert.False(manager.State.ClaudePermissions);
        Assert.Equal(ControlReply.Failed, Control(manager).Execute(["claude-permissions", "maybe"]).ExitCode);

        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-permissions");
        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-permission");
    }
}
