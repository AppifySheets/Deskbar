using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Remote;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// `claude-hook`: the one verb Claude Code's hooks run (claude-hook.cmd, ClaudeSkill in the app). The hook's JSON comes
// in as `--json`, the session's folder as `--from`, and how the session was started as `--entry` and `--attended`.
// The reply's output is what the session reads, so for the events that only ask for the user it is empty. Design:
// docs/superpowers/specs/2026-11-22-tasks-board-design.md; plan Task 7.
public class RemoteControlClaudeHookTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("iam.ge");
        return manager;
    }

    static ControlReply Run(WorkspaceManager manager, params string[] args) => new RemoteControl(manager).Execute(args);

    Guid DesktopOf(WorkspaceManager manager, string workspace) => manager.State.Workspaces.Single(w => w.Name == workspace).DesktopId!.Value;

    void Editor(WorkspaceManager manager, nint hwnd, string folder, string workspace)
    {
        var window = new WindowInfo(new WindowHandle(hwnd), 100, "Code", @"C:\VS Code\Code.exe", $"main.cs - {folder} - Visual Studio Code", null);
        desktops.WindowPlacements[window.Handle] = DesktopOf(manager, workspace);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    void StandOn(WorkspaceManager manager, string workspace)
    {
        desktops.CurrentDesktopId = DesktopOf(manager, workspace);
        desktops.CurrentChangedSubject.OnNext(desktops.CurrentDesktopId);
    }

    bool Blinks(WorkspaceManager manager, string workspace) =>
        manager.WindowsByWorkspace().Value.Workspaces.Single(g => g.Workspace.Name == workspace).WantsAttention;

    static string Hook(string hookEvent) =>
        $$"""{"session_id":"92943450","transcript_path":"x","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"{{hookEvent}}"}""";

    static string[] HookArgs(string hookEvent) =>
        ["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", @"C:\repos\TaskSpaces", "--json", Hook(hookEvent)];

    // Notification (a permission prompt) and Stop (a reply finished) still ask for the user exactly as `attention` did
    // when the script ran it: the session's workspace blinks. Nothing comes back for the session to read.
    [Theory]
    [InlineData("Notification")]
    [InlineData("Stop")]
    public void Notification_and_stop_still_ask(string hookEvent)
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        StandOn(manager, "iam.ge");

        var reply = Run(manager, HookArgs(hookEvent));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("", reply.Output);
        Assert.True(Blinks(manager, "Deskbar"));
    }

    // Petre: "deskbar workspace was blinking but the app in it was not, why not?" Five VS Code windows showed the
    // TaskSpaces folder, so the folder named none of them. The session's name, read from the transcript the hook
    // points at, picks its window: that one glows, and the others do not.
    [Theory]
    [InlineData("Notification")]
    [InlineData("Stop")]
    public void The_session_name_picks_the_asking_window_out_of_several_on_one_folder(string hookEvent)
    {
        var manager = Started();
        Titled(manager, 0x10, "Deskbar: tasks board, wi… - TaskSpaces - Visual Studio Code", "Deskbar");
        Titled(manager, 0x11, "Deskbar: fix flaky tests - TaskSpaces - Visual Studio Code", "Deskbar");
        StandOn(manager, "iam.ge");
        var transcript = Path.Combine(Path.GetTempPath(), $"deskbar-transcript-{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllText(transcript, """{"type":"custom-title","customTitle":"Deskbar: fix flaky tests","sessionId":"s1"}""" + "\n");
            var json = $$"""{"session_id":"s1","transcript_path":{{System.Text.Json.JsonSerializer.Serialize(transcript)}},"cwd":"C:\\repos\\TaskSpaces","hook_event_name":"{{hookEvent}}"}""";

            Run(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", @"C:\repos\TaskSpaces", "--json", json);

            var running = manager.WindowsByWorkspace().Value.Workspaces.Single(g => g.Workspace.Name == "Deskbar").Running;
            Assert.True(Blinks(manager, "Deskbar"));
            Assert.True(running.Single(r => r.Window.Handle == new WindowHandle(0x11)).Asks);
            Assert.False(running.Single(r => r.Window.Handle == new WindowHandle(0x10)).Asks);
        }
        finally
        {
            File.Delete(transcript);
        }
    }

    // Without a name that narrows them (here the transcript path leads nowhere), several windows on one folder still
    // blink the workspace and light no window, as before: a guess would light the wrong one.
    [Fact]
    public void Without_a_name_several_windows_on_one_folder_glow_none()
    {
        var manager = Started();
        Titled(manager, 0x10, "Deskbar: tasks board, wi… - TaskSpaces - Visual Studio Code", "Deskbar");
        Titled(manager, 0x11, "Deskbar: fix flaky tests - TaskSpaces - Visual Studio Code", "Deskbar");
        StandOn(manager, "iam.ge");

        Run(manager, HookArgs("Stop"));

        Assert.True(Blinks(manager, "Deskbar"));
        Assert.DoesNotContain(manager.WindowsByWorkspace().Value.Workspaces.Single(g => g.Workspace.Name == "Deskbar").Running, r => r.Asks);
    }

    void Titled(WorkspaceManager manager, nint hwnd, string title, string workspace)
    {
        var window = new WindowInfo(new WindowHandle(hwnd), 100, "Code", @"C:\VS Code\Code.exe", title, null);
        desktops.WindowPlacements[window.Handle] = DesktopOf(manager, workspace);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    // An ask from a folder no VS Code window shows is still exit 0 and silent: a hook must never print an error into
    // the session.
    [Fact]
    public void An_ask_from_an_unknown_folder_is_silent()
    {
        var reply = Run(Started(), "claude-hook", "--from", @"C:\nowhere", "--json", Hook("Stop"));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("", reply.Output);
    }

    // A copy of Deskbar with no task service (RemoteControl's `tasks` left null) answers the task events with nothing
    // and blinks nothing.
    [Theory]
    [InlineData("SessionStart")]
    [InlineData("UserPromptSubmit")]
    [InlineData("SessionEnd")]
    public void Without_tasks_the_task_events_answer_nothing(string hookEvent)
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        StandOn(manager, "iam.ge");

        var reply = Run(manager, HookArgs(hookEvent));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("", reply.Output);
        Assert.False(Blinks(manager, "Deskbar"));
    }

    // JSON that is not a hook's is the one refusal (exit 1). The script sends stderr nowhere and exits 0 anyway, so
    // the session still sees nothing.
    [Fact]
    public void A_hook_whose_json_does_not_parse_is_refused()
    {
        var reply = Run(Started(), "claude-hook", "--from", @"C:\x", "--json", "not json");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
    }

    [Fact]
    public void A_hook_with_no_json_is_refused() =>
        Assert.Equal(ControlReply.Failed, Run(Started(), "claude-hook", "--from", @"C:\x").ExitCode);

    // --- the client's half (ControlArguments) ---------------------------------------------------

    // The client adds its own folder, as it does for attention, when the script had no CLAUDE_PROJECT_DIR to pass.
    [Fact]
    public void The_client_adds_its_folder_to_claude_hook() =>
        Assert.Equal(["claude-hook", "--entry", "cli", "--from", @"C:\work"],
            ControlArguments.WithCallerFolder(["claude-hook", "--entry", "cli"], @"C:\work"));

    // The hook's JSON is the client's stdin, sent on as one argument. Only claude-hook reads stdin: any other command
    // run from a terminal would sit waiting on the keyboard.
    [Fact]
    public void The_client_sends_its_stdin_as_the_json_of_claude_hook_only()
    {
        Assert.Equal(["claude-hook", "--from", @"C:\x", "--json", "{}"],
            ControlArguments.WithHookInput(["claude-hook", "--from", @"C:\x"], () => "{}"));
        Assert.Equal(["windows"],
            ControlArguments.WithHookInput(["windows"], () => throw new InvalidOperationException("stdin read for windows")));
        // Already given (a person testing the verb by hand): stdin is left alone.
        Assert.Equal(["claude-hook", "--json", "{}"],
            ControlArguments.WithHookInput(["claude-hook", "--json", "{}"], () => throw new InvalidOperationException("stdin read twice")));
    }

    // Deskbar-reports #117: the client knows a PostToolUse hook from its JSON, and gives only that one the longer patience
    // with a busy pipe (ControlClient.ToolHookPatience). Any other event, any other verb, or JSON that does not read, is not it.
    [Fact]
    public void Only_a_claude_hook_carrying_a_PostToolUse_event_is_the_tool_hook()
    {
        Assert.True(ControlArguments.IsToolRanHook(["claude-hook", "--from", @"C:\x", "--json", """{"hook_event_name":"PostToolUse","tool_name":"Bash"}"""]));
        Assert.False(ControlArguments.IsToolRanHook(["claude-hook", "--json", """{"hook_event_name":"UserPromptSubmit"}"""]));
        Assert.False(ControlArguments.IsToolRanHook(["claude-hook", "--json", "{}"]));
        Assert.False(ControlArguments.IsToolRanHook(["claude-hook", "--json", "not json"]));
        Assert.False(ControlArguments.IsToolRanHook(["claude-hook", "--json"]));
        Assert.False(ControlArguments.IsToolRanHook(["claude-hook"]));
        // claude-mail runs after a tool call too, but only with a message waiting; it keeps the hooks' short waits.
        Assert.False(ControlArguments.IsToolRanHook(["claude-mail", "--json", """{"hook_event_name":"PostToolUse"}"""]));
    }

    // Deskbar not running is not the session's business: the hook prints nothing and exits 0. Every other command keeps
    // its exit 2.
    [Fact]
    public void A_hook_that_finds_no_deskbar_is_quiet()
    {
        var down = new ControlReply(ControlReply.NotRunning, "Deskbar is not running");

        Assert.Equal(new ControlReply(ControlReply.Ok, ""), ControlArguments.HookReply(["claude-hook"], down));
        Assert.Equal(down, ControlArguments.HookReply(["windows"], down));
    }

    // Petre: `task add` takes `-` for its title too, read from stdin, so a note with quotes or & in it is safe from a
    // script as well; it lands on the caller's workspace (or --workspace) as any note does.
    [Fact]
    public void Task_add_takes_its_title_from_stdin()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        const string title = "Buy \"the good\" soap & tablets > 2";

        var args = ControlArguments.WithInput(["task", "add", "-", "--from", Repo], () => title + "\n");
        var reply = Ran(manager, [.. args]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(IdOf(manager, "Deskbar"), Titled(title).WorkspaceId.Value);
        Assert.Equal(["task", "add", title, "--workspace", "none"],
            ControlArguments.WithInput(["task", "add", "-", "--workspace", "none"], () => title));
        Assert.Equal("task add (33 characters) --workspace none", ControlArguments.ForTrace(["task", "add", title, "--workspace", "none"]));
    }

    // Task a5e77647: --important and --urgent take no value, so the `-` after one is the title's place, not the flag's
    // value. It used to be skipped like --session's value: stdin was never read and the note was titled "-". The
    // trace had the same blind spot and wrote the title after such a flag in full.
    [Fact]
    public void A_dash_after_a_valueless_flag_reads_stdin()
    {
        const string title = "Buy \"the good\" soap & tablets > 2";

        Assert.Equal(["task", "add", "--important", title, "--from", Repo],
            ControlArguments.WithInput(["task", "add", "--important", "-", "--from", Repo], () => title + "\n"));
        Assert.Equal(["task", "add", "--urgent", "--important", title],
            ControlArguments.WithInput(["task", "add", "--urgent", "--important", "-"], () => title));
        Assert.Equal(["task", "add", "--workspace", "-", "--urgent", title],
            ControlArguments.WithInput(["task", "add", "--workspace", "-", "--urgent", "-"], () => title));
        Assert.Equal("task add --important (6 characters) --from C:\\x",
            ControlArguments.ForTrace(["task", "add", "--important", "secret", "--from", @"C:\x"]));
        Assert.Equal("task add --urgent (6 characters) --workspace none",
            ControlArguments.ForTrace(["task", "add", "--urgent", "secret", "--workspace", "none"]));
    }

    // The same note made end to end: the title from stdin, the flag set.
    [Fact]
    public void Task_add_important_takes_its_title_from_stdin()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        const string title = "Call \"them\" back & confirm";

        var reply = Ran(manager, [.. ControlArguments.WithInput(["task", "add", "--important", "-", "--from", Repo], () => title + "\n")]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(Titled(title).Important);
    }

    // Review of PR B, I-1: free text never rides cmd's command line. Each text-taking form takes `-` for its text and the
    // client puts its stdin there, the heredoc's last line break dropped; a `-` that is an option's value is not text.
    [Theory]
    [InlineData("status-line")]
    [InlineData("ask")]
    [InlineData("comment")]
    [InlineData("new")]
    [InlineData("later")]
    public void A_text_form_takes_its_text_from_stdin(string verb)
    {
        const string text = "set \"a > pwned.txt\" & echo INJECTED | more <x";

        Assert.Equal(["task", verb, text, "--session", "s1", "--from", @"C:\x"],
            ControlArguments.WithInput(["task", verb, "-", "--session", "s1", "--from", @"C:\x"], () => text + "\n"));
        Assert.Equal(["task", verb, "--session", "s1", text],
            ControlArguments.WithInput(["task", verb, "--session", "s1", "-"], () => text + "\r\n"));
    }

    [Fact]
    public void Only_a_text_forms_dash_reads_stdin()
    {
        string Never() => throw new InvalidOperationException("stdin read");

        Assert.Equal(["task", "done", "--session", "-"], ControlArguments.WithInput(["task", "done", "--session", "-"], Never));
        Assert.Equal(["task", "ask", "--session", "-"], ControlArguments.WithInput(["task", "ask", "--session", "-"], Never));
        Assert.Equal(["task", "ask", "plain"], ControlArguments.WithInput(["task", "ask", "plain"], Never));
        Assert.Equal(["move", "-"], ControlArguments.WithInput(["move", "-"], Never));
    }

    // The text arrives at the task exactly as written: quotes, &, |, < and > included.
    [Fact]
    public void Text_with_quotes_and_cmd_operators_arrives_intact()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        const string text = "checking \"x & echo INJECTED\" now | then > pwned.txt <in";
        Said(manager, "s1", Repo, "new", "Tasks board");

        var args = ControlArguments.WithInput(["task", "status-line", "-", "--session", "s1", "--from", Repo], () => text + "\n");
        var reply = Ran(manager, [.. args]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(text, Titled("Tasks board").StatusLine);
    }

    // `task brief - --session s1` (spec docs/superpowers/specs/2026-12-10-task-issue-design.md): the brief rides stdin like
    // every free text, quotes and cmd operators intact, and lands on the session's own task.
    [Fact]
    public void The_session_sets_its_brief_from_stdin()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        const string text = "Chose \"A\" & not B | because > C";
        Said(manager, "s1", Repo, "new", "Tasks board");

        var args = ControlArguments.WithInput(["task", "brief", "-", "--session", "s1", "--from", Repo], () => text + "\n");
        var reply = Ran(manager, [.. args]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(text, Titled("Tasks board").Brief.Value.Text);
    }

    // Review of PR B, M-4: a session's words are traced as their length; a comment's task id stays.
    [Fact]
    public void A_tasks_text_is_traced_as_its_length()
    {
        Assert.Equal("task ask (13 characters) --session s1 --from C:\\x",
            ControlArguments.ForTrace(["task", "ask", "OK to merge? ", "--session", "s1", "--from", @"C:\x"]));
        Assert.Equal("task comment 3f2a (6 characters) --from C:\\x",
            ControlArguments.ForTrace(["task", "comment", "3f2a", "secret", "--from", @"C:\x"]));
        Assert.DoesNotContain("secret", ControlArguments.ForTrace(["task", "status-line", "secret", "--session", "s1"]));
        Assert.DoesNotContain("secret", ControlArguments.ForTrace(["task", "new", "secret", "--session", "s1"]));
        Assert.DoesNotContain("secret", ControlArguments.ForTrace(["task", "later", "secret", "--session", "s1"]));
        Assert.Equal("task close 3f2a", ControlArguments.ForTrace(["task", "close", "3f2a"]));
    }

    // Review of Task 7, I-2: the app traces every `ctl` request, and a claude-hook's --json carries the user's prompt
    // and Claude's last reply. Tracing is often on, and a problem report carries the trace, so a hook is traced as its
    // event, its session and the JSON's length only. Every other command is traced as it was.
    [Fact]
    public void A_hook_is_traced_without_its_json()
    {
        var json = """{"session_id":"92943450","cwd":"C:\\x","hook_event_name":"UserPromptSubmit","prompt":"my secret plan"}""";

        var traced = ControlArguments.ForTrace(["claude-hook", "--entry", "cli", "--attended", "1", "--from", @"C:\x", "--json", json]);

        Assert.DoesNotContain("secret", traced);
        Assert.Contains("UserPromptSubmit", traced);
        Assert.Contains("92943450", traced);
        Assert.Contains($"{json.Length}", traced);
        Assert.DoesNotContain("secret", ControlArguments.ForTrace(["claude-hook", "--json", "{\"prompt\":\"my secret plan\""]));
        Assert.Equal("move x --title y", ControlArguments.ForTrace(["move", "x", "--title", "y"]));
    }

    // --- the setting -----------------------------------------------------------------------------

    // On by default (stored as its negation), and `claude-tasks` is the remote twin of Manage's box.
    [Fact]
    public void Claude_tasks_turns_the_setting_off_and_on()
    {
        var manager = Started();
        Assert.True(manager.State.ClaudeTasks);

        Assert.Equal(ControlReply.Ok, Run(manager, "claude-tasks", "off").ExitCode);
        Assert.False(manager.State.ClaudeTasks);
        Assert.Equal(ControlReply.Ok, Run(manager, "claude-tasks", "on").ExitCode);
        Assert.True(manager.State.ClaudeTasks);
        Assert.Equal(ControlReply.Failed, Run(manager, "claude-tasks", "maybe").ExitCode);
    }

    // Sessions keep tasks only while Deskbar also teaches Claude Code: both settings write into the same files. Turning
    // the teaching off leaves the stored choice alone, so turning it back on brings the tasks back as they were.
    [Fact]
    public void Turning_teach_off_turns_the_tasks_off_too()
    {
        var manager = Started();
        Assert.True(manager.State.ClaudeTasksInEffect);

        Assert.True(manager.SetClaudeSkill(false).IsSuccess);
        Assert.False(manager.State.ClaudeTasksInEffect);
        Assert.True(manager.State.ClaudeTasks);

        Assert.True(manager.SetClaudeSkill(true).IsSuccess);
        Assert.True(manager.State.ClaudeTasksInEffect);
    }

    [Fact]
    public void Claude_tasks_is_in_the_help()
    {
        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-tasks");
        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-hook");
    }

    // The automatic resume of open tasks' sessions (AppState.ClaudeResume; spec 2026-11-23-tasks-open-claude-sessions,
    // "The setting"): on by default, `claude-resume` is the remote twin of Manage's box, and it is in effect only while
    // sessions keep tasks at all, which keeps the stored choice when the tasks go off and come back.
    [Fact]
    public void Claude_resume_turns_the_setting_off_and_on()
    {
        var manager = Started();
        Assert.True(manager.State.ClaudeResume);
        Assert.True(manager.State.ClaudeResumeInEffect);

        Assert.Equal(ControlReply.Ok, Run(manager, "claude-resume", "off").ExitCode);
        Assert.False(manager.State.ClaudeResume);
        Assert.Equal(ControlReply.Ok, Run(manager, "claude-resume", "on").ExitCode);
        Assert.True(manager.State.ClaudeResume);
        Assert.Equal(ControlReply.Failed, Run(manager, "claude-resume", "maybe").ExitCode);

        Assert.True(manager.SetClaudeTasks(false).IsSuccess);
        Assert.False(manager.State.ClaudeResumeInEffect);
        Assert.True(manager.State.ClaudeResume);
        Assert.True(manager.SetClaudeTasks(true).IsSuccess);
        Assert.True(manager.State.ClaudeResumeInEffect);

        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-resume");
    }

    // Task e52e33cb: the model task sessions start on. Opus until set, any alias or full name after, and never a
    // value that would hand the choice back to Claude Code's own settings.
    [Fact]
    public void Claude_model_reads_and_sets_the_model_task_sessions_start_on()
    {
        var manager = Started();
        Assert.Equal("opus", manager.State.ClaudeTaskModelInEffect);
        Assert.Contains("opus", Run(manager, "claude-model").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "claude-model", "sonnet").ExitCode);
        Assert.Equal("sonnet", manager.State.ClaudeTaskModelInEffect);
        Assert.Contains("sonnet", Run(manager, "claude-model").Output);

        Assert.Equal(ControlReply.Failed, Run(manager, "claude-model", "--bare").ExitCode);
        Assert.Equal("sonnet", manager.State.ClaudeTaskModelInEffect);

        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-model");
    }

    // C1 of the limit-resume fix: the cap on running task sessions. 10 until set, at least 1, and it survives a save and
    // a load of state.json (a state.json from before it reads as the default).
    [Fact]
    public void Claude_max_sessions_reads_sets_and_keeps_the_cap()
    {
        var manager = Started();
        Assert.Equal(10, manager.State.ClaudeMaxSessionsInEffect);
        Assert.Contains("10", Run(manager, "claude-max-sessions").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "claude-max-sessions", "4").ExitCode);
        Assert.Equal(4, manager.State.ClaudeMaxSessionsInEffect);
        Assert.Contains("4", Run(manager, "claude-max-sessions").Output);

        Assert.Equal(ControlReply.Failed, Run(manager, "claude-max-sessions", "0").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "claude-max-sessions", "lots").ExitCode);
        Assert.Equal(4, manager.State.ClaudeMaxSessionsInEffect);

        var json = System.Text.Json.JsonSerializer.Serialize(manager.State);
        Assert.Equal(4, System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(json)!.ClaudeMaxSessionsInEffect);
        Assert.Equal(10, (manager.State with { ClaudeMaxSessions = 0 }).ClaudeMaxSessionsInEffect);

        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-max-sessions");
    }

    // The question chime (Deskbar-reports #12): off by default, the pipe turns it on and off, a state.json keeps it.
    [Fact]
    public void Question_sound_is_off_until_turned_on()
    {
        var manager = Started();
        Assert.False(manager.State.QuestionSound);
        Assert.Contains("\"questionSound\": \"off\"", Run(manager, "question-sound").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "question-sound", "on").ExitCode);
        Assert.True(manager.State.QuestionSound);
        Assert.Contains("\"questionSound\": \"on\"", Run(manager, "question-sound", "status").Output);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(
            System.Text.Json.JsonSerializer.Serialize(manager.State))!.QuestionSound);

        Assert.Equal(ControlReply.Failed, Run(manager, "question-sound", "loud").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "question-sound", "off").ExitCode);
        Assert.False(manager.State.QuestionSound);
    }

    // The task-issue switches (task-issue design, TaskIssueRepos): `task-issues on|off|clear <owner|owner/repo>`, a state.json
    // keeps them, one from before them reads None, and a key of another shape is refused.
    [Fact]
    public void Task_issues_on_and_clear_change_the_switches()
    {
        var manager = Started();
        Assert.Same(Deskbar.Core.Tasks.IssueRepoSwitches.None, manager.State.TaskIssueSwitches);

        Assert.Equal(ControlReply.Ok, Run(manager, "task-issues", "on", "Acme").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "task-issues", "off", "Acme/Site").ExitCode);
        Assert.True(manager.State.TaskIssueSwitches.Owners["acme"]);
        Assert.False(manager.State.TaskIssueSwitches.Repos["acme/site"]);

        var list = Run(manager, "task-issues", "list").Output;
        Assert.Contains("acme on", list);
        Assert.Contains("acme/site off", list);

        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(
            System.Text.Json.JsonSerializer.Serialize(manager.State))!;
        Assert.True(roundTrip.TaskIssueSwitches.Owners["acme"]);
        Assert.False(roundTrip.TaskIssueSwitches.Repos["acme/site"]);
        Assert.Equal(Deskbar.Core.Tasks.IssueRepoSwitches.None.Owners.Count,
            System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>("{}")!.TaskIssueSwitches.Owners.Count);

        Assert.Equal(ControlReply.Ok, Run(manager, "task-issues", "clear", "acme").ExitCode);
        Assert.Empty(manager.State.TaskIssueSwitches.Owners);
        Assert.Equal(ControlReply.Failed, Run(manager, "task-issues", "on", "a/b/c").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "task-issues", "maybe", "acme").ExitCode);
        Assert.Contains(ControlUsage.All, c => c.Verb == "task-issues");
    }

    // The machine-busy hold (task c454d19a): on by default at the measured 80% CPU, 90% memory and 2 minutes; the pipe turns
    // it off and sets each number within its range, and a state.json from before it reads as the defaults.
    [Fact]
    public void Machine_busy_reads_sets_and_keeps_its_settings()
    {
        var manager = Started();
        Assert.Equal(new Deskbar.Core.Tasks.BusySettings(true, 80, 90, 2), manager.State.BusySettings);
        Assert.Contains("\"machineBusy\": \"on\"", Run(manager, "machine-busy").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "machine-busy", "off").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "machine-busy-cpu", "70").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "machine-busy-memory", "85%").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "machine-busy-minutes", "5").ExitCode);
        Assert.Equal(new Deskbar.Core.Tasks.BusySettings(false, 70, 85, 5), manager.State.BusySettings);

        Assert.Equal(ControlReply.Failed, Run(manager, "machine-busy-cpu", "120").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "machine-busy-minutes", "0").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "machine-busy-memory", "lots").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "machine-busy", "maybe").ExitCode);
        Assert.Equal(new Deskbar.Core.Tasks.BusySettings(false, 70, 85, 5), manager.State.BusySettings);

        var json = System.Text.Json.JsonSerializer.Serialize(manager.State);
        Assert.Equal(manager.State.BusySettings, System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(json)!.BusySettings);
        Assert.Equal(new Deskbar.Core.Tasks.BusySettings(true, 80, 90, 2), (manager.State with { MachineBusyOff = false, MachineBusyCpu = null, MachineBusyMemory = null, MachineBusyMinutes = null }).BusySettings);
    }

    // --- sessions join or create a task (plan Task 8) --------------------------------------------
    //
    // The hooks with a real TaskService behind them, and the session-facing `task` forms the briefing tells a session
    // to run. The clock is fixed, the store keeps nothing, and the long-path lookup is a stand-in that knows
    // one 8.3 name.

    readonly TaskService tasks = new(new MemoryTaskStore(), () => new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    const string Repo = @"C:\repos\TaskSpaces";

    // GetLongPathNameW's answer for the one short form used here.
    static string LongPath(string path) =>
        path.Equals(@"C:\repos\TASKSP~1", StringComparison.OrdinalIgnoreCase) ? Repo : path;

    ControlReply Ran(WorkspaceManager manager, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, longPath: LongPath).Execute(args);

    // `extra` is more of the hook's fields, each with its leading comma (the Stop hook's stop_hook_active, say).
    static string HookOf(string hookEvent, string session, string? source, string extra = "") =>
        $$"""{"session_id":"{{session}}","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"{{hookEvent}}"{{(source is null ? "" : $",\"source\":\"{source}\"")}}{{extra}}}""";

    // One hook, as the script runs it for an attended VS Code session (attended "0" for a headless one).
    string Hooked(WorkspaceManager manager, string hookEvent, string session = "s1", string? source = null,
        string from = Repo, string attended = "1", string extra = "")
    {
        var reply = Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", attended, "--from", from,
            "--json", HookOf(hookEvent, session, source, extra));
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        return reply.Output;
    }

    // A session-facing `task` form, as a session runs it from its folder (the client appends --from).
    ControlReply Said(WorkspaceManager manager, string session, string from, params string[] form) =>
        Ran(manager, ["task", .. form, "--session", session, "--from", from]);

    Guid IdOf(WorkspaceManager manager, string name) => manager.State.Workspaces.Single(w => w.Name == name).Id;

    TaskItem Titled(string title) => tasks.Board.Tasks.Single(t => t.Title == title);

    // Recurring tasks (docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, task 0b78269e): a session sets a repeat
    // on its OWN task, in the repo of the folder it was started in (a worktree is stored as its repo).
    [Fact]
    public void A_session_sets_a_repeat_on_its_own_task_in_its_repo()
    {
        var manager = Started();
        Hooked(manager, "SessionStart");
        Said(manager, "s1", Repo + @"\.claude\worktrees\x", "new", "Check the inbox");

        var reply = Said(manager, "s1", Repo + @"\.claude\worktrees\x", "repeat", "daily", "09:00", "--model", "haiku");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var repeat = Titled("Check the inbox").Repeat.Value;
        Assert.Equal("daily 09:00", repeat.Schedule.Text);
        Assert.Equal("haiku", repeat.Model);
        Assert.Equal(Repo, repeat.Folder);

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "repeat", "off").ExitCode);
        Assert.True(Titled("Check the inbox").Repeat.HasNoValue);
    }

    [Fact]
    public void A_session_without_a_task_is_refused()
    {
        var manager = Started();
        var before = tasks.Board;

        var reply = Said(manager, "nobody", Repo, "repeat", "daily", "09:00");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("has no open task", reply.Output);
        Assert.Same(before, tasks.Board);
    }

    // The spec's "What a session is offered": the open tasks on the session's own workspace, notes included, plus the
    // open Claude tasks on no workspace. Petre's notes on no workspace (errands) and other workspaces' tasks are not.
    [Fact]
    public void A_new_session_is_offered_its_workspaces_tasks()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        // Ruling 57: only a note Petre assigned to Claude is offered; one still on him is not.
        tasks.Assign(tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar")).Value.Id, Assignee.Claude);
        tasks.AddNote("Still mine", IdOf(manager, "Deskbar"));
        tasks.AddNote("Dishwasher tablets", Maybe<Guid>.None);
        tasks.AddNote("Portal accounts", IdOf(manager, "iam.ge"));
        tasks.Create("Free Claude work", Maybe<Guid>.None, tasks.NewSession("old", @"C:\elsewhere"));

        var briefing = Hooked(manager, "SessionStart", source: "startup");

        Assert.Contains("s1", briefing);
        Assert.Contains("Fix the strip", briefing);
        Assert.Contains("Free Claude work", briefing);
        Assert.DoesNotContain("Dishwasher tablets", briefing);
        Assert.DoesNotContain("Still mine", briefing);
        Assert.DoesNotContain("Portal accounts", briefing);
        Assert.Contains("task join <id> --session s1", briefing);
    }

    // Task d8c152cf: a session started outside VS Code (Petre's run in the terminal windows Deskbar opens) was offered
    // only the free Claude tasks, because the offer list asked the VS Code window alone for the workspace. It now falls
    // back the way `task new` does (task f905b1a7): the workspace of the latest task worked on in the session's repo, a
    // worktree counting as its repo.
    [Fact]
    public void A_session_without_a_vs_code_window_is_offered_its_repos_workspaces_tasks()
    {
        var manager = Started();
        tasks.Create("Store listing", IdOf(manager, "Deskbar"), tasks.NewSession("old", Repo));
        tasks.Assign(tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar")).Value.Id, Assignee.Claude);
        tasks.Assign(tasks.AddNote("Portal accounts", IdOf(manager, "iam.ge")).Value.Id, Assignee.Claude);

        var briefing = Hooked(manager, "SessionStart", source: "startup", from: Repo + @"\.claude\worktrees\strip");

        Assert.Contains("Fix the strip", briefing);
        Assert.DoesNotContain("Portal accounts", briefing);
    }

    // Ruling 62: `task answered` settles the session's comments since its ask; `task comment-settle <comment-id>` settles
    // one of its own and refuses another session's; `task list` shows the settled time in the thread.
    [Fact]
    public void Answering_and_comment_settle_fold_a_sessions_comments()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", "Merge?");
        Said(manager, "s1", Repo, "comment", "detail of the question");
        Said(manager, "s1", Repo, "comment", "second");
        // The ask put the question into the thread first (task 968c2216), so the session's two comments come after it.
        Assert.True(Titled("Tasks board").Comments[0].Asks);
        var detail = Titled("Tasks board").Comments[1].Id.ToString();
        var second = Titled("Tasks board").Comments[2].Id.ToString();

        // Another session cannot settle it, and nothing changes.
        var refused = Said(manager, "s2", Repo, "comment-settle", detail);
        Assert.Equal(ControlReply.Failed, refused.ExitCode);
        Assert.True(Titled("Tasks board").Comments[1].Settled.HasNoValue);

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "comment-settle", second).ExitCode);
        Assert.True(Titled("Tasks board").Comments[2].Settled.HasValue);

        Said(manager, "s1", Repo, "answered");
        Assert.All(Titled("Tasks board").Comments, c => Assert.True(c.Settled.HasValue));
        var thread = System.Text.Json.JsonDocument.Parse(Ran(manager, "task", "list").Output).RootElement[0].GetProperty("thread");
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, thread[0].GetProperty("settled").ValueKind);
    }

    // --- the Stop hook asks a parked session to say so (stalled tasks, spec 2026-11-23-stalled-claude-tasks-design.md) ---
    //
    // When a session's turn ends with its task still In progress and Claude's, and nothing of its own running in the
    // background, the Stop hook blocks the stop ONCE with a reason telling it to run `task ask` if the next move is Petre's.

    WorkspaceManager WithTask(string session = "s1")
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, session, Repo, "new", "Tasks board");
        return manager;
    }

    static System.Text.Json.JsonElement Json(string output) => System.Text.Json.JsonDocument.Parse(output).RootElement;

    [Fact]
    public void Stop_on_a_parked_task_asks_the_session_to_say_so()
    {
        var output = Hooked(WithTask(), "Stop");

        Assert.Equal("block", Json(output).GetProperty("decision").GetString());
        Assert.Equal(SessionBriefing.ParkedNudge, Json(output).GetProperty("reason").GetString());
    }

    // The wake ledger (WakeLedger, Deskbar task ec5efb52): the parked nudge is recorded for the session and its task,
    // whichever road it took; an ordinary Stop that nudges nothing records nothing.
    [Fact]
    public void A_parked_nudge_is_recorded_in_the_wake_ledger()
    {
        var manager = WithTask();
        var wakes = new List<WakeEntry>();
        var control = new RemoteControl(manager, tasks: tasks, longPath: LongPath, recordWake: wakes.Add);
        string Stop(string extra = "") => control.Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo,
            "--json", HookOf("Stop", "s1", null, extra)]).Output;

        Assert.Equal("block", Json(Stop()).GetProperty("decision").GetString());
        Stop(",\"stop_hook_active\":true");

        var entry = Assert.Single(wakes);
        Assert.Equal(("s1", WakeReason.Parked), (entry.SessionId, entry.Reason));
        Assert.Equal(tasks.Board.TaskOf("s1").Map(t => t.Id), entry.TaskId);
    }

    // Report Deskbar-reports #166: the reply names the wake it starts, so a hosted session's server can record it beside the
    // session's transcript (HostedCallRunner sends it as ProxyReply.Wake); a Stop that nudges nothing names none.
    [Fact]
    public void A_parked_nudge_names_its_wake_on_the_reply()
    {
        var control = new RemoteControl(WithTask(), tasks: tasks, longPath: LongPath);
        ControlReply Stop(string extra = "") => control.Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo,
            "--json", HookOf("Stop", "s1", null, extra)]);

        Assert.Equal(WakeReason.Parked, Stop().Wake);
        Assert.Null(Stop(",\"stop_hook_active\":true").Wake);
    }

    [Fact]
    public void Stop_after_a_nudge_lets_the_session_stop() =>
        Assert.Equal("", Hooked(WithTask(), "Stop", extra: ",\"stop_hook_active\":true"));

    [Fact]
    public void Stop_with_background_work_lets_the_session_stop() =>
        Assert.Equal("", Hooked(WithTask(), "Stop", extra: ",\"background_tasks\":[{\"type\":\"monitor\"}]"));

    // Task 777a8519: a Stop let through ends the turn for the cap on running sessions (TaskService.TurnsEnded), even with
    // a background job still running, which is exactly the session `claude agents` goes on calling busy/working.
    [Fact]
    public void A_stop_let_through_marks_the_turn_over()
    {
        Hooked(WithTask(), "Stop", extra: ",\"background_tasks\":[{\"type\":\"monitor\"}]");

        Assert.True(tasks.TurnsEnded.ContainsKey("s1"));
    }

    // A Stop Deskbar blocks goes on as the same turn, with no prompt to mark it started again, so it is not marked over.
    [Fact]
    public void A_stop_Deskbar_blocks_does_not_mark_the_turn_over()
    {
        var output = Hooked(WithTask(), "Stop");

        Assert.Equal("block", Json(output).GetProperty("decision").GetString());
        Assert.False(tasks.TurnsEnded.ContainsKey("s1"));
    }

    // Task 5dd21d5c: a turn stopped by Esc, a stop request or a refused permission runs no Stop hook. Claude Code 2.1.335's
    // Interrupt event ends it instead, so the session no longer reads as mid-turn until its next Stop.
    [Fact]
    public void An_interrupt_ends_the_turn_a_prompt_began()
    {
        var manager = WithTask();
        Hooked(manager, "UserPromptSubmit", extra: PromptField("carry on"));
        Assert.True(tasks.TurnRunning("s1"));

        Assert.Equal("", Hooked(manager, "Interrupt", source: "user", extra: ",\"reason\":\"stop\",\"via\":\"terminal\""));

        Assert.False(tasks.TurnRunning("s1"));
    }

    // A subagent's own hook (agent_id set) is not the session's turn, the rule TurnBegan keeps for its prompts.
    [Fact]
    public void A_subagents_interrupt_leaves_the_sessions_turn_running()
    {
        var manager = WithTask();
        Hooked(manager, "UserPromptSubmit", extra: PromptField("carry on"));

        Hooked(manager, "Interrupt", source: "user", extra: ",\"reason\":\"stop\",\"agent_id\":\"a1\"");

        Assert.True(tasks.TurnRunning("s1"));
    }

    // --- the Stop hook catches a question asked only in the chat (Deskbar task 3255bcf5, ClosingQuestion) ---

    const string Asks = ",\"last_assistant_message\":\"The plan is being written.\\n\\nShould I add the clipboard item? It is easy to slip in.\"";
    const string Background = ",\"background_tasks\":[{\"type\":\"agent\"}]";

    // The miss that started it: a subagent still ran, which excuses the parked nudge but not this one.
    [Fact]
    public void Stop_on_a_closing_question_with_background_work_asks_for_task_ask()
    {
        var output = Hooked(WithTask(), "Stop", extra: Asks + Background);

        Assert.Equal("block", Json(output).GetProperty("decision").GetString());
        Assert.Equal(SessionBriefing.QuestionNudge, Json(output).GetProperty("reason").GetString());
    }

    // Where the parked nudge would fire, the question nudge takes its place: one nudge, the sharper one.
    [Fact]
    public void A_closing_question_takes_the_parked_nudges_place() =>
        Assert.Equal(SessionBriefing.QuestionNudge, Json(Hooked(WithTask(), "Stop", extra: Asks)).GetProperty("reason").GetString());

    [Fact]
    public void A_closing_question_is_recorded_in_the_wake_ledger()
    {
        var manager = WithTask();
        var wakes = new List<WakeEntry>();
        var control = new RemoteControl(manager, tasks: tasks, longPath: LongPath, recordWake: wakes.Add);

        control.Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", "s1", null, Asks + Background)]);

        Assert.Equal(("s1", WakeReason.ClosingQuestion), (Assert.Single(wakes).SessionId, Assert.Single(wakes).Reason));
    }

    // A task already waiting on its question: the reply is restating it, the commonest closing question measured.
    [Fact]
    public void A_closing_question_on_a_task_with_its_question_open_lets_the_session_stop()
    {
        var manager = WithTask();
        Said(manager, "s1", Repo, "ask", "Add the clipboard item?");

        Assert.Equal("", Hooked(manager, "Stop", extra: Asks + Background));
    }

    // A Done task already shows under Waiting on you, and `task ask` would move it out of Done (review of the branch).
    [Fact]
    public void A_closing_question_on_a_done_task_lets_the_session_stop()
    {
        var manager = WithTask();
        Said(manager, "s1", Repo, "done");

        Assert.Equal("", Hooked(manager, "Stop", extra: Asks + Background));
    }

    // Once per turn: the stop after a block carries stop_hook_active, and the session may stop quietly.
    [Fact]
    public void A_closing_question_after_a_nudge_lets_the_session_stop() =>
        Assert.Equal("", Hooked(WithTask(), "Stop", extra: Asks + Background + ",\"stop_hook_active\":true"));

    // A reply with no closing question and background work still goes through, as before.
    [Fact]
    public void A_reply_without_a_closing_question_and_background_work_lets_the_session_stop() =>
        Assert.Equal("", Hooked(WithTask(), "Stop", extra: Reply + Background));

    [Fact]
    public void Stop_on_a_task_waiting_on_Petre_lets_the_session_stop()
    {
        var manager = WithTask();
        Said(manager, "s1", Repo, "ask", "Merge?");

        Assert.Equal("", Hooked(manager, "Stop"));
    }

    [Fact]
    public void Stop_from_a_headless_session_never_blocks()
    {
        var manager = WithTask();

        Assert.Equal("", Hooked(manager, "Stop", attended: "0"));
    }

    [Fact]
    public void Stop_without_a_task_lets_the_session_stop()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        Assert.Equal("", Hooked(manager, "Stop"));
    }

    [Fact]
    public void Stop_while_sessions_keep_no_tasks_lets_the_session_stop()
    {
        var manager = WithTask();
        Run(manager, "claude-tasks", "off");

        Assert.Equal("", Hooked(manager, "Stop"));
    }

    [Fact]
    public void Stop_still_blinks_when_it_blocks()
    {
        var manager = WithTask();
        StandOn(manager, "iam.ge");

        var output = Hooked(manager, "Stop");

        Assert.Equal("block", Json(output).GetProperty("decision").GetString());
        Assert.True(Blinks(manager, "Deskbar"));
    }

    // --- the quiet road (task 8710ac09): a session with a live waiter gets its Stop nudge in its inbox, not a block ---
    //
    // Claude Code shows every blocking Stop hook as "Stop hook reported a problem" in yellow, and a waiter's wake as one
    // line (measured 2026-11-26). So where a waiter can take it, the nudge goes into the inbox and the stop goes through.

    string HookedWithInbox(WorkspaceManager manager, string hookEvent, string extra = "") =>
        new RemoteControl(manager, tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow))
            .Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf(hookEvent, "s1", null, extra)])
            .Output;

    static string PromptField(string prompt) => ",\"prompt\":" + System.Text.Json.JsonSerializer.Serialize(prompt);

    string Inbox(string session = "s1") =>
        File.Exists(Path.Combine(InboxFolder, session + ".md")) ? File.ReadAllText(Path.Combine(InboxFolder, session + ".md")) : "";

    [Fact]
    public void Stop_with_a_waiter_puts_the_nudge_in_the_inbox_and_lets_the_stop_through()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");

            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal(WakeEcho.For(SessionBriefing.ParkedNudge, ""), Inbox().Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    [Fact]
    public void Stop_without_a_waiter_still_blocks()
    {
        try
        {
            var output = HookedWithInbox(WithTask(), "Stop");

            Assert.Equal("block", Json(output).GetProperty("decision").GetString());
            Assert.Equal("", Inbox());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // The loop guard: the waiter's wake is a new turn, whose Stop carries no stop_hook_active. A turn that began with a
    // nudge is not nudged again; the next turn that did not is.
    [Fact]
    public void A_turn_begun_by_a_nudge_is_not_nudged_again()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");
            var woken = "<task-notification>\n<summary>Deskbar</summary>\n</task-notification>\nStop hook blocking error from command \"Stop\": "
                + SessionBriefing.ParkedNudge;

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(woken));
            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal("", Inbox());

            HookedWithInbox(manager, "UserPromptSubmit", PromptField("carry on"));
            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal(WakeEcho.For(SessionBriefing.ParkedNudge, ""), Inbox().Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Review of the branch: a comment that shared the waiter's wake with a nudge is work, so that turn may be nudged.
    [Fact]
    public void A_turn_begun_by_a_nudge_and_a_comment_may_be_nudged()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");
            var both = SessionBriefing.ParkedNudge + "\n\n" + SessionBriefing.Commented(Titled("Tasks board"), "look at this");

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(both));
            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal(WakeEcho.For(SessionBriefing.ParkedNudge, ""), Inbox().Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Deskbar task 72929f75: a subagent's hand-back that Claude Code queues while the nudged turn still runs starts no turn
    // of its own, so it must not wipe that turn's mark; it used to, and the turn's Stop was nudged a second time.
    const string HandBack =
        "Another Claude session sent a message:\n<agent-message from=\"ad1408d297de9c093\">\n[Subagent hand-back] done\n</agent-message>";

    string WokenByNudge => "<task-notification>\n<summary>Deskbar</summary>\n</task-notification>\nStop hook blocking error from command \"Stop\": "
        + SessionBriefing.ParkedNudge;

    [Fact]
    public void A_hand_back_queued_mid_turn_keeps_the_nudge_mark()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(WokenByNudge));
            HookedWithInbox(manager, "UserPromptSubmit", PromptField(HandBack));

            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal("", Inbox());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // The other side of the same rule: once the nudged turn's Stop has ended it, a hand-back starts a turn of its own, which
    // did not begin with a nudge and may be nudged.
    [Fact]
    public void A_hand_back_after_the_nudged_turn_ended_starts_a_turn_that_may_be_nudged()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(WokenByNudge));
            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal("", Inbox());

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(HandBack));
            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal(WakeEcho.For(SessionBriefing.ParkedNudge, ""), Inbox().Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Review of the branch: a turn can look running when it is not (no Stop came: an Esc interrupt, a cut-off). A waiter's
    // wake carrying a comment is wrapped in Claude Code's notice too, but it is Deskbar's and always begins a turn, so it
    // still clears the stale mark and its turn may be nudged.
    [Fact]
    public void A_comment_wake_clears_the_mark_even_when_no_stop_ended_the_nudged_turn()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");
            var commentWake = "<task-notification>\n<summary>Deskbar</summary>\n</task-notification>\n"
                + SessionBriefing.Commented(Titled("Tasks board"), "look at this");

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(WokenByNudge));
            HookedWithInbox(manager, "UserPromptSubmit", PromptField(commentWake));

            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal(WakeEcho.For(SessionBriefing.ParkedNudge, ""), Inbox().Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // The user's own words mid-turn still decide the mark, as before: only a prompt that is not theirs keeps it.
    [Fact]
    public void The_users_words_mid_turn_still_clear_the_nudge_mark()
    {
        try
        {
            var manager = WithTask();
            Waited(manager, "s1");

            HookedWithInbox(manager, "UserPromptSubmit", PromptField(WokenByNudge));
            HookedWithInbox(manager, "UserPromptSubmit", PromptField("and also look at the tray"));

            Assert.Equal("", HookedWithInbox(manager, "Stop"));
            Assert.Equal(WakeEcho.For(SessionBriefing.ParkedNudge, ""), Inbox().Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Ruling 57: the assignee follows the session. `task ask` hands the task to Petre, `task answered` back to Claude, and
    // `task done` to Petre, who closes it.
    [Fact]
    public void A_sessions_forms_move_the_assignee()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Assert.Equal(Assignee.Claude, Titled("Tasks board").Assignee);

        Said(manager, "s1", Repo, "ask", "Ship it?");
        Assert.Equal(Assignee.Me, Titled("Tasks board").Assignee);

        Said(manager, "s1", Repo, "answered");
        Assert.Equal(Assignee.Claude, Titled("Tasks board").Assignee);

        Said(manager, "s1", Repo, "done");
        Assert.Equal(Assignee.Me, Titled("Tasks board").Assignee);
    }

    // Ruling 34: resuming a session whose task is Done keeps it Done. Since 2026-11-23 the user's next message keeps it
    // Done as well (it may only ask about the finished work); the session reopens it with `task join` when it is more work.
    [Fact]
    public void A_done_task_stays_done_through_a_resume_and_a_prompt_until_the_session_joins_it()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "done");
        Hooked(manager, "SessionEnd");

        Hooked(manager, "SessionStart", source: "resume");

        Assert.Equal(TaskStatus.Done, Titled("Tasks board").Status);
        Assert.True(Titled("Tasks board").HasLiveSession);

        Hooked(manager, "UserPromptSubmit");

        Assert.Equal(TaskStatus.Done, Titled("Tasks board").Status);

        Said(manager, "s1", Repo, "join", Titled("Tasks board").Id.ToString());

        Assert.Equal(TaskStatus.InProgress, Titled("Tasks board").Status);
    }

    // Review focus 4: a resumed session (same id) keeps its task instead of being asked to pick again, even after the
    // session had ended; it is live on it again. Compacting a session that never ended keeps it too.
    [Fact]
    public void A_resumed_session_keeps_its_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));
        Hooked(manager, "SessionStart", source: "startup");
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "new", "Tasks board").ExitCode);
        Hooked(manager, "SessionEnd");
        Assert.False(Titled("Tasks board").HasLiveSession);

        var resumed = Hooked(manager, "SessionStart", source: "resume");

        Assert.Contains("Tasks board", resumed);
        Assert.DoesNotContain("Fix the strip", resumed);
        Assert.DoesNotContain("task join <id>", resumed);
        Assert.True(Titled("Tasks board").HasLiveSession);
        Assert.Contains("Tasks board", Hooked(manager, "SessionStart", source: "compact"));
    }

    // Ruling 49: a prompt no longer settles a question. Any message counts as a prompt, including a /loop or scheduled
    // check-in that is not the user answering, so the task keeps waiting and the blink stays; the one line the session
    // reads names the question and says how to resolve it once it is settled.
    [Fact]
    public void A_prompt_leaves_a_waiting_task_waiting_and_names_the_question()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        StandOn(manager, "iam.ge");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", "OK to merge?");
        Assert.True(Blinks(manager, "Deskbar"));

        var line = Hooked(manager, "UserPromptSubmit");

        Assert.Equal(TaskStatus.WaitingOnYou, Titled("Tasks board").Status);
        Assert.Equal("OK to merge?", Titled("Tasks board").Question.Value);
        Assert.True(Blinks(manager, "Deskbar"));
        Assert.Contains("OK to merge?", line);
        Assert.Contains("task answered --session s1", line);
        Assert.Single(line.Trim().Split('\n'));
    }

    // A long question is cut in the reminder, as titles are.
    [Fact]
    public void The_reminder_cuts_a_long_question()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", new string('q', 400));

        var line = Hooked(manager, "UserPromptSubmit");

        Assert.DoesNotContain(new string('q', 81), line);
        Assert.Contains("task answered --session s1", line);
    }

    // `task answered`: the session says the question is settled. The task goes back to In progress, the question goes
    // and the workspace stops blinking.
    [Fact]
    public void Answered_resumes_the_task_and_clears_the_blink()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        StandOn(manager, "iam.ge");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", "OK to merge?");
        Assert.True(Blinks(manager, "Deskbar"));

        var reply = Said(manager, "s1", Repo, "answered");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(TaskStatus.InProgress, Titled("Tasks board").Status);
        Assert.True(Titled("Tasks board").Question.HasNoValue);
        Assert.False(Blinks(manager, "Deskbar"));
    }

    // A task that does not wait is left as it is, and the command still succeeds: a session may run it needlessly.
    [Fact]
    public void Answered_on_a_task_that_is_not_waiting_is_a_successful_no_op()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "done");
        var before = tasks.Board;

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "answered").ExitCode);

        Assert.Same(before, tasks.Board);
        Assert.Equal(TaskStatus.Done, Titled("Tasks board").Status);
    }

    // Only the session's own task: another session's waiting task keeps waiting.
    [Fact]
    public void Answered_touches_only_the_sessions_own_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s2", Repo, "new", "Store listing");
        Said(manager, "s2", Repo, "ask", "Which price?");

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "answered").ExitCode);

        Assert.Equal(TaskStatus.WaitingOnYou, Titled("Store listing").Status);
        Assert.Equal("Which price?", Titled("Store listing").Question.Value);
    }

    // Like the other own-task forms, it needs --session, and a session with no task is refused.
    [Fact]
    public void Answered_needs_a_session_with_a_task()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Failed, Said(manager, "s1", Repo, "answered").ExitCode);
        Assert.Equal(ControlReply.Failed, Ran(manager, "task", "answered", "--from", Repo).ExitCode);
    }

    [Fact]
    public void Help_lists_task_answered() =>
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments.StartsWith("answered --session", StringComparison.Ordinal));

    // Petre closed the task under a live session: its next prompt is told so, and that `task join` reopens it when the
    // message carries on with that work (task 327e3cd0), or `task new` for anything else. The prompt itself reopens
    // nothing; the join does.
    [Fact]
    public void A_closed_task_tells_the_session_it_can_join_it_again_or_start_a_new_one()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        var id = Titled("Tasks board").Id;
        Assert.True(tasks.Close(id, stoppingClaude: true).IsSuccess);

        var line = Hooked(manager, "UserPromptSubmit");

        Assert.Contains("closed", line);
        Assert.Contains($"task join {id.ToString()[..8]} --session s1", line);
        Assert.Contains("task new - --session s1", line);
        Assert.Equal(TaskStatus.Closed, Titled("Tasks board").Status);

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "join", id.ToString()[..8]).ExitCode);

        Assert.Equal(TaskStatus.InProgress, Titled("Tasks board").Status);
        Assert.Single(tasks.Board.Tasks);
    }

    // Task 327e3cd0: Petre closed the task, then resumed its session to keep talking about the same subject. The resume
    // reopens the task and puts the session back on it, and the briefing says so, instead of offering nothing and
    // leaving the session to make a duplicate.
    [Fact]
    public void A_resumed_session_reopens_its_closed_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "done");
        Assert.True(tasks.Close(Titled("Tasks board").Id, stoppingClaude: true).IsSuccess);
        Hooked(manager, "SessionEnd");

        var briefing = Hooked(manager, "SessionStart", source: "resume");

        var task = Titled("Tasks board");
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.HasLiveSession);
        Assert.True(task.Assignee.IsClaude);
        Assert.Contains("resuming this session reopened it", briefing);
        Assert.Contains("Tasks board", briefing);
        Assert.DoesNotContain("no open tasks", briefing);
        Assert.DoesNotContain("closed your task", Hooked(manager, "UserPromptSubmit"));
        Assert.Single(tasks.Board.Tasks);
    }

    // Only a resume reopens: a compact is the same session carrying on, so a task closed under it stays closed and its
    // prompt line still offers the choice. A resume of a session that moved on to an open task rejoins that one.
    [Fact]
    public void A_compact_leaves_a_closed_task_closed_and_a_later_open_task_wins_a_resume()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Assert.True(tasks.Close(Titled("Tasks board").Id, stoppingClaude: true).IsSuccess);

        var compacted = Hooked(manager, "SessionStart", source: "compact");

        Assert.Equal(TaskStatus.Closed, Titled("Tasks board").Status);
        Assert.DoesNotContain("reopened", compacted);

        Said(manager, "s1", Repo, "new", "Store listing");
        Hooked(manager, "SessionEnd");
        Hooked(manager, "SessionStart", source: "resume");

        Assert.Equal(TaskStatus.Closed, Titled("Tasks board").Status);
        Assert.True(Titled("Store listing").HasLiveSession);
    }

    // Task f905b1a7: "tasks added to the deskbar by claude sessions should be given proper workspaces, not none". With no
    // VS Code window on its folder (Petre's sessions run in terminal windows), a session's new task goes where the
    // latest task worked on in its repo went, and a worktree of the repo counts as the repo.
    [Fact]
    public void A_session_without_a_vs_code_window_makes_its_task_where_its_repos_latest_task_went()
    {
        var manager = Started();
        tasks.Create("Store listing", IdOf(manager, "Deskbar"), tasks.NewSession("old", Repo));

        var reply = Said(manager, "s1", Repo + @"\.claude\worktrees\task-workspace", "new", "Tasks board");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(IdOf(manager, "Deskbar"), Titled("Tasks board").WorkspaceId.Value);
    }

    // A session's follow-up note goes where the session's own task is, when no VS Code window says otherwise: the note
    // belongs with the work it follows up, even in a folder the board has never seen.
    [Fact]
    public void A_note_for_later_goes_on_the_sessions_own_tasks_workspace()
    {
        var manager = Started();
        var note = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", note.Id.ToString());

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "later", "Rename the guard").ExitCode);

        Assert.Equal(IdOf(manager, "iam.ge"), Titled("Rename the guard").WorkspaceId.Value);
    }

    // Task 54139aa1: Deskbar starts a follow-up by itself (TaskPickup), so `later`'s reply tells the filing session, with
    // the new task's id, how to finish one it then does itself.
    [Fact]
    public void A_note_for_later_says_deskbar_starts_it_and_how_to_finish_it_yourself()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", source.Id.ToString());

        var reply = Said(manager, "s1", @"C:\scratch\probe", "later", "Rename the guard");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("\"pickup\"", reply.Output);
        Assert.Contains($"deskbar task status {Titled("Rename the guard").Id:D} done", reply.Output);
    }

    // Deskbar-reports #101 and #102: a session filing work that must run on one PC pins it as it files it, so placement
    // honours the pin from the task's first session on. `later`, `subtask` and `add` take --on as `task start` does; the
    // pin shows in the reply as startOn; auto is no pin; a word no machine has is refused before anything is filed.
    [Fact]
    public void A_filed_task_takes_its_run_on_pin()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", source.Id.ToString());

        var later = Said(manager, "s1", @"C:\scratch\probe", "later", "Answer thread 209", "--on", "DESKTOP-EUMPUNP");
        var first = Said(manager, "s1", @"C:\scratch\probe", "later", "--on", "infisical", "Answer thread 212");
        var subtask = Said(manager, "s1", @"C:\scratch\probe", "subtask", "Write to production", "--no-start", "--on", "here");
        var added = Said(manager, "s1", @"C:\scratch\probe", "add", "Rotate the key", "--on", "auto");

        Assert.Equal(ControlReply.Ok, later.ExitCode);
        Assert.Contains("\"startOn\": \"DESKTOP-EUMPUNP\"", later.Output);
        Assert.Equal("DESKTOP-EUMPUNP", Titled("Answer thread 209").StartOn.GetValueOrDefault());
        Assert.Equal("infisical", Titled("Answer thread 212").StartOn.GetValueOrDefault());
        Assert.Equal(ControlReply.Ok, subtask.ExitCode);
        Assert.Equal("here", Titled("Write to production").StartOn.GetValueOrDefault());
        Assert.Equal(ControlReply.Ok, added.ExitCode);
        Assert.False(Titled("Rotate the key").StartOn.HasValue);
    }

    [Fact]
    public void A_bad_run_on_word_files_nothing()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", source.Id.ToString());

        Assert.NotEqual(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "later", "Answer thread 209", "--on", "my pc").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "subtask", "Write it", "--on", "a/b").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "add", "Rotate it", "--on", "a/b").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "later", "Answer it", "--on").ExitCode);

        Assert.DoesNotContain(tasks.Board.Tasks, t => t.Title is "Answer thread 209" or "Write it" or "Rotate it" or "Answer it");
    }

    // Task fa1e6a74: a note a session adds while it works says where it came from. `later` links it as related to the
    // session's own task, stored on the note and read both ways, so the task lists the note too.
    [Fact]
    public void A_note_for_later_is_related_to_the_sessions_own_task()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", source.Id.ToString());

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "later", "Rename the guard").ExitCode);

        var note = Titled("Rename the guard");
        Assert.Equal([source.Id], note.Related);
        Assert.Contains(tasks.Board.RelatedOf(source.Id), t => t.Id == note.Id);
    }

    // Task 72358c2f (Petre: "when claude creates subtasks, they shouldn't be notes; notes are for me only"): what a session
    // adds for later is Claude's work, never one of his notes, with or without a task of its own to link it to. It starts
    // nothing: no session is on it.
    [Fact]
    public void A_follow_up_for_later_is_Claudes_not_a_note()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", source.Id.ToString());
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "later", "Rename the guard").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s2", Repo, "later", "Rename the strip").ExitCode);

        Assert.Equal(Assignee.Claude, Titled("Rename the guard").Assignee);
        Assert.Equal(Assignee.Claude, Titled("Rename the strip").Assignee);
        Assert.Empty(Titled("Rename the guard").Sessions);
        Assert.Equal(TaskStatus.Backlog, Titled("Rename the guard").Status);
    }

    // A session with no open task has nothing to link to: `later` still adds the plain note, as before, on the workspace
    // its folder's editor window is in.
    [Fact]
    public void A_note_for_later_from_a_session_without_a_task_is_a_plain_note()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "later", "Rename the guard").ExitCode);

        Assert.Empty(Titled("Rename the guard").Related);
        Assert.Equal(IdOf(manager, "Deskbar"), Titled("Rename the guard").WorkspaceId.Value);
    }

    // Deskbar task 017f912b: a subagent filed 25 tasks with its caller's session id mistyped, from a script running in
    // %TEMP%. No window, no own task and no repo answered, and every task went on no workspace without a word. Now that
    // is refused, nothing is filed, and the reply says what to check.
    [Fact]
    public void A_note_for_later_with_no_task_and_no_workspace_is_refused()
    {
        var manager = Started();
        var source = tasks.AddNote("Read the reports", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", @"C:\repos\personalized-health", "join", source.Id.ToString());

        // s1 mistyped as s7, run from a temp folder: neither names a workspace.
        var reply = Said(manager, "s7", @"C:\Users\me\AppData\Local\Temp\filer", "later", "Help button: each page's own help");

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("Session s7 has no open task", reply.Output);
        Assert.DoesNotContain(tasks.Board.Tasks, t => t.Title == "Help button: each page's own help");
    }

    // The refusal is only for a session Deskbar knows no open task of: one working on a free task (no workspace) still
    // files its follow-up, free like its source, from any folder.
    [Fact]
    public void A_note_for_later_from_a_session_on_a_free_task_is_still_filed()
    {
        var manager = Started();
        var source = tasks.AddNote("Personal errand", Maybe<Guid>.None).Value;
        Said(manager, "s1", @"C:\scratch\probe", "join", source.Id.ToString());

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", @"C:\scratch\probe", "later", "Pay the bill").ExitCode);

        Assert.False(Titled("Pay the bill").WorkspaceId.HasValue);
        Assert.Equal([source.Id], Titled("Pay the bill").Related);
    }

    // `task add` with --session is `later` with the script form's flags: the note keeps its flags and workspace and is
    // related to the session's own task.
    [Fact]
    public void A_task_added_with_a_session_is_related_to_the_sessions_own_task()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", Repo, "join", source.Id.ToString());

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "add", "Exempt the dev host", "--workspace", "Deskbar", "--important").ExitCode);

        var note = Titled("Exempt the dev host");
        Assert.Equal([source.Id], note.Related);
        Assert.Equal(IdOf(manager, "Deskbar"), note.WorkspaceId.Value);
        Assert.True(note.Important);
    }

    // A subtask of the session's own task already says where it came from on its parent line: no related link on top.
    [Fact]
    public void A_task_added_with_a_session_under_its_own_task_is_not_also_related()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", Repo, "join", source.Id.ToString());

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "add", "Rename the guard", "--parent", source.Id.ToString()).ExitCode);

        var note = Titled("Rename the guard");
        Assert.Equal(source.Id, note.ParentId.Value);
        Assert.Empty(note.Related);
    }

    // The script form, without --session, has no source task and links nothing.
    [Fact]
    public void A_task_added_without_a_session_is_not_related()
    {
        var manager = Started();
        var source = tasks.AddNote("Fix the strip", IdOf(manager, "iam.ge")).Value;
        Said(manager, "s1", Repo, "join", source.Id.ToString());

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "add", "Rename the guard", "--workspace", "Deskbar", "--from", Repo).ExitCode);

        Assert.Empty(Titled("Rename the guard").Related);
        Assert.Empty(tasks.Board.RelatedOf(source.Id));
    }

    // The VS Code window still comes first: the repo's history only fills in when no window answers.
    [Fact]
    public void The_vs_code_window_still_beats_the_repos_history()
    {
        var manager = Started();
        tasks.Create("Store listing", IdOf(manager, "iam.ge"), tasks.NewSession("old", Repo));
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        Said(manager, "s1", Repo, "new", "Tasks board");

        Assert.Equal(IdOf(manager, "Deskbar"), Titled("Tasks board").WorkspaceId.Value);
    }

    // Review focus 5: a session in a folder no VS Code window shows, and no task of the board was worked on, makes a
    // task on no workspace, still Claude's.
    [Fact]
    public void A_session_outside_any_vs_code_window_makes_a_free_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        var reply = Said(manager, "s1", @"C:\scratch\probe", "new", "Probe the hooks");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(Titled("Probe the hooks").WorkspaceId.HasNoValue);
        Assert.True(Titled("Probe the hooks").IsClaudes);
        Assert.Equal(TaskStatus.InProgress, Titled("Probe the hooks").Status);
    }

    // An 8.3 short path with forward slashes (the SDK run in the probes) still finds the VS Code window, and the
    // session's folder is kept in its long form.
    [Fact]
    public void A_short_path_with_forward_slashes_finds_the_sessions_workspace()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        Said(manager, "s1", "C:/repos/TASKSP~1/", "new", "Tasks board");

        Assert.Equal(IdOf(manager, "Deskbar"), Titled("Tasks board").WorkspaceId.Value);
        Assert.Equal(Repo, Titled("Tasks board").Sessions.Single().Folder);
    }

    // `task ask` puts the task on Waiting on you with its question and asks for Petre, as `attention` does.
    [Fact]
    public void Ask_waits_on_you_and_blinks_the_workspace()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        StandOn(manager, "iam.ge");
        Said(manager, "s1", Repo, "new", "Tasks board");

        var reply = Said(manager, "s1", Repo, "ask", "OK to merge?");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(TaskStatus.WaitingOnYou, Titled("Tasks board").Status);
        Assert.Equal("OK to merge?", Titled("Tasks board").Question.Value);
        Assert.True(Blinks(manager, "Deskbar"));
    }

    // A session settles only its own task: `done` marks the task it is live on, not another session's or a note.
    [Fact]
    public void Done_marks_only_the_sessions_own_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s2", Repo, "new", "Store listing");

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "done").ExitCode);

        Assert.Equal(TaskStatus.Done, Titled("Tasks board").Status);
        Assert.Equal(TaskStatus.InProgress, Titled("Store listing").Status);
        Assert.Equal(TaskStatus.Backlog, Titled("Fix the strip").Status);
    }

    // The rest of a session's forms: join an offered task, keep its status line, comment on it in markdown (signed by
    // the session), and leave a follow-up note for later on its workspace.
    [Fact]
    public void A_session_joins_keeps_its_status_line_comments_and_leaves_a_note()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        var note = tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar")).Value;

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "join", note.Id.ToString()[..8]).ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "status-line", "waiting for CI").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "comment", "**Found it**: the guard").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "later", "Rename the guard").ExitCode);

        var joined = Titled("Fix the strip");
        Assert.True(joined.IsClaudes);
        Assert.Equal(TaskStatus.InProgress, joined.Status);
        Assert.Equal("waiting for CI", joined.StatusLine);
        Assert.Equal("s1", joined.Comments.Single().SessionId.Value);
        Assert.Equal(IdOf(manager, "Deskbar"), Titled("Rename the guard").WorkspaceId.Value);
        Assert.Equal(TaskStatus.Backlog, Titled("Rename the guard").Status);
    }

    // A form that acts on the session's own task needs one: refused, and nothing changes.
    [Fact]
    public void A_session_with_no_task_is_refused_and_nothing_changes()
    {
        var manager = Started();
        var before = tasks.Board;

        Assert.Equal(ControlReply.Failed, Said(manager, "s1", Repo, "done").ExitCode);
        Assert.Equal(ControlReply.Failed, Said(manager, "s1", Repo, "ask", "OK?").ExitCode);
        Assert.Equal(ControlReply.Failed, Ran(manager, "task", "done", "--from", Repo).ExitCode);
        Assert.Same(before, tasks.Board);
    }

    // Headless sessions (`claude -p`, SDK runs, scheduled agents) read nothing and change nothing.
    [Fact]
    public void A_headless_session_changes_nothing()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", "OK to merge?");
        var before = tasks.Board;

        Assert.Equal("", Hooked(manager, "SessionStart", session: "s1", source: "startup", attended: "0"));
        Assert.Equal("", Hooked(manager, "UserPromptSubmit", session: "s1", attended: "0"));
        Assert.Equal("", Hooked(manager, "SessionEnd", session: "s1", attended: "0"));

        Assert.Same(before, tasks.Board);
    }

    // With "Claude Code sessions keep their tasks" off (or Teach off), a stale task hook says and changes nothing.
    [Fact]
    public void With_the_setting_off_the_task_events_say_nothing()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Assert.True(manager.SetClaudeTasks(false).IsSuccess);
        var before = tasks.Board;

        Assert.Equal("", Hooked(manager, "SessionStart", source: "startup"));
        Assert.Equal("", Hooked(manager, "UserPromptSubmit"));
        Assert.Equal("", Hooked(manager, "SessionEnd"));
        Assert.Same(before, tasks.Board);
    }

    // SessionEnd marks the session ended; the task stays open with "no live session".
    [Fact]
    public void A_session_ending_leaves_its_task_open()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        Assert.Equal("", Hooked(manager, "SessionEnd"));

        Assert.False(Titled("Tasks board").HasLiveSession);
        Assert.Equal(TaskStatus.InProgress, Titled("Tasks board").Status);
    }

    // Review focus 1: a background session's SessionEnd arrives when its turn finishes, while `claude agents` still
    // lists it. The hook still ends it (it cannot tell), and the next reconcile with the session listed revives it.
    // Its hooks carry ATTENDED=0 and a job directory (--job), which is what lets them through at all.
    [Fact]
    public void SessionEnd_of_a_background_session_still_listed_keeps_it_live()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        const string session = "884c127f-9633-40eb-bed7-593800bca40f";
        Said(manager, session, Repo, "new", "Tasks board");

        var reply = Ran(manager, "claude-hook", "--entry", "cli", "--attended", "0", "--job", @"C:\jobs\884c127f",
            "--from", Repo, "--json", HookOf("SessionEnd", session, null));

        // Final review, item 13: while sessions keep tasks the list is read every 15 seconds and is the truth, so the
        // turn's SessionEnd no longer ends it at all (the board used to flicker "ended" until the next poll).
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(Titled("Tasks board").HasLiveSession);

        // When it really goes, the list says so.
        tasks.Reconcile([]);
        Assert.False(Titled("Tasks board").HasLiveSession);
    }

    // Deskbar-reports #165: a poll whose list was read before a resumed session rejoined ends its entry again, and the
    // resume's first prompt came a moment later. That prompt was told the session had no task. A prompt proves the
    // session runs, so it puts the session back on its task (RemoteControl.Relapsed) and hears its own task's line.
    [Fact]
    public void A_prompt_puts_a_session_the_poll_just_ended_back_on_its_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Usage alarm");
        tasks.Reconcile([]);
        Assert.False(Titled("Usage alarm").HasLiveSession);

        var line = Hooked(manager, "UserPromptSubmit");

        Assert.True(Titled("Usage alarm").HasLiveSession);
        Assert.Contains("your task is", line);
        Assert.DoesNotContain("no task yet", line);
    }

    // What keeps an entry ended keeps it ended under a prompt too: the user's End (Deskbar-reports #32).
    [Fact]
    public void A_prompt_does_not_put_a_session_the_user_ended_back_on_its_task()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Usage alarm");
        tasks.EndedByUser(Titled("Usage alarm").Id, "s1");

        Hooked(manager, "UserPromptSubmit");

        Assert.False(Titled("Usage alarm").HasLiveSession);
    }

    // A SessionEnd whose job folder names ANOTHER session (a `claude -p` run from a background session's shell inherits
    // it) is not that background session's: it ends what it names, as any other SessionEnd does.
    [Fact]
    public void SessionEnd_with_an_inherited_job_folder_still_ends_the_session()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--job", @"C:\jobs\884c127f",
            "--from", Repo, "--json", HookOf("SessionEnd", "s1", null));

        Assert.False(Titled("Tasks board").HasLiveSession);
    }

    static string EndedBy(string session, string reason) =>
        $$"""{"session_id":"{{session}}","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"SessionEnd","reason":"{{reason}}"}""";

    // Ruling 19: /clear starts a fresh conversation in the same window. The cleared session is marked replaced (the
    // keeper never resumes it) and the session that starts with source "clear" in the same folder takes its place on
    // the task, which keeps its status.
    [Fact]
    public void After_clear_the_new_session_takes_the_cleared_ones_place()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", "OK to merge?");

        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", EndedBy("s1", "clear"));
        var cleared = Titled("Tasks board").Sessions.Single(s => s.Id == "s1");
        Assert.True(cleared.Replaced);
        Assert.False(cleared.IsLive);

        // The folder arrives in another spelling (forward slashes, a trailing separator): still the same folder.
        var briefing = Hooked(manager, "SessionStart", session: "s2", source: "clear", from: "C:/repos/TaskSpaces/");

        var task = Titled("Tasks board");
        Assert.True(task.Sessions.Single(s => s.Id == "s2").IsLive);
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        // Briefed on its task, not offered a choice.
        Assert.Contains("Tasks board", briefing);
        Assert.Single(tasks.Board.Tasks);
    }

    // A session that starts with source "clear" where nothing was cleared, or in another folder, is offered tasks as
    // any new session is, and joins nothing by itself.
    [Fact]
    public void A_clear_start_with_no_clear_in_its_folder_joins_nothing()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", EndedBy("s1", "clear"));

        Hooked(manager, "SessionStart", session: "s2", source: "clear", from: @"C:\repos\Other");
        Hooked(manager, "SessionStart", session: "s3", source: "startup");

        Assert.DoesNotContain(tasks.Board.Tasks.SelectMany(t => t.Sessions), s => s.Id is "s2" or "s3");
    }

    // Unmeasured whether /clear keeps the session id. If it does, the same id starts again and rejoins as a fresh
    // entry: no longer replaced, so the keeper may resume it later like any other.
    [Fact]
    public void A_cleared_session_starting_again_under_its_own_id_is_no_longer_replaced()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", EndedBy("s1", "clear"));

        Hooked(manager, "SessionStart", session: "s1", source: "clear");

        var session = Titled("Tasks board").Sessions.Single();
        Assert.True(session.IsLive);
        Assert.False(session.Replaced);
    }

    // Ruling 17: SessionStart and UserPromptSubmit from a session a person is at record it as attended, which is what
    // ClaudeSessions adopts; a headless one (`claude -p`, listed by `claude agents` as interactive) never is.
    [Fact]
    public void Attended_hooks_record_the_session_and_headless_ones_do_not()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        Hooked(manager, "SessionStart", session: "person", source: "startup");
        Hooked(manager, "UserPromptSubmit", session: "typist");
        Hooked(manager, "SessionStart", session: "script", source: "startup", attended: "0");
        Hooked(manager, "UserPromptSubmit", session: "script", attended: "0");
        Hooked(manager, "SessionEnd", session: "ender");

        Assert.True(tasks.WasAttended("person"));
        Assert.True(tasks.WasAttended("typist"));
        Assert.False(tasks.WasAttended("script"));
        Assert.False(tasks.WasAttended("ender"));
    }

    // --- the manager session is left out of tasks (manager session design, Task 6) ---

    const string ManagerDir = @"C:\State\manager";

    // A hook run from the manager's own folder, against a control that knows where that is.
    // `inFront`: whether the manager's window is the one in front (task 2c5de076, TaskSessionCommands.ManagerInFront).
    // `inboxPage`: the task whose page is open in the Inbox (task fcdf47f1, TaskSessionCommands.InboxPage).
    string ManagerHook(WorkspaceManager manager, string hookEvent, string session = "mgr", string source = "startup", string extra = "",
        bool inFront = false, Guid? inboxPage = null) =>
        new RemoteControl(manager, tasks: tasks, longPath: LongPath,
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    ManagerFolder = ManagerDir,
                    ManagerInFront = _ => inFront,
                    InboxPage = () => inboxPage is { } id ? id : Maybe<Guid>.None,
                })
            .Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", ManagerDir,
                "--json", HookOf(hookEvent, session, source, extra)]).Output;

    [Fact]
    public void Manager_session_start_gets_the_manager_line_not_the_join_offer()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        var briefing = ManagerHook(manager, "SessionStart");

        Assert.Contains("manager session", briefing);
        Assert.Contains("mgr", briefing);
        Assert.DoesNotContain("has no task yet", briefing);
        Assert.DoesNotContain("task join", briefing);
        Assert.DoesNotContain("Fix the strip", briefing);
    }

    [Fact]
    public void Manager_prompt_gets_nothing() =>
        Assert.Equal("", ManagerHook(Started(), "UserPromptSubmit"));

    // Task fcdf47f1, "current is the task open in the inbox": the user's message to the manager gets one line naming the
    // task whose page the Inbox showed as it was sent; a Deskbar wake does not, and a page whose task is gone names nothing.
    [Fact]
    public void Manager_prompt_from_the_user_names_the_task_open_in_the_inbox()
    {
        var manager = Started();
        var open = tasks.AddNote("add file download", IdOf(manager, "Deskbar")).Value;

        var line = ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"why is the current task not done\"", inboxPage: open.Id);

        Assert.StartsWith(ManagerSession.OpenTaskOpening, line);
        Assert.Contains($"{open.Id.ToString()[..8]} \"add file download\"", line);
    }

    [Fact]
    public void Manager_prompt_names_no_task_for_a_wake_or_a_task_that_is_gone()
    {
        var manager = Started();
        var open = tasks.AddNote("add file download", IdOf(manager, "Deskbar")).Value;

        Assert.Equal("", ManagerHook(manager, "UserPromptSubmit", extra: $",\"prompt\":\"{ManagerWakes.Prefix} Since your last look:\"", inboxPage: open.Id));
        Assert.Equal("", ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"hi\"", inboxPage: Guid.NewGuid()));
        Assert.Equal("", ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"hi\""));
    }

    // The user's reply to the manager clears its open question (task 61e4d143, ManagerQuestion.AfterPrompt); the hook
    // still answers nothing, so a prompt costs no tokens.
    static WorkspaceManager WithOpenQuestion(WorkspaceManager manager)
    {
        manager.SetManagerSession(new ManagerRecord("mgr", new DateOnly(2026, 11, 25), Question: "Which first?", AskedAt: DateTimeOffset.UnixEpoch));
        return manager;
    }

    [Fact]
    public void Manager_prompt_from_the_user_clears_its_question_and_answers_nothing()
    {
        var manager = WithOpenQuestion(Started());

        var answer = ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"yes, close it\"");

        Assert.Equal("", answer);
        Assert.Null(manager.State.Manager!.Question);
        Assert.Null(manager.State.Manager.AskedAt);
    }

    [Fact]
    public void Manager_prompt_that_is_a_deskbar_wake_leaves_the_question()
    {
        var manager = WithOpenQuestion(Started());

        ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"Deskbar wake. Since your last look:\"");

        Assert.Equal("Which first?", manager.State.Manager!.Question);
    }

    // --- the manager's answer to the user asks for their attention (task 2c5de076, ManagerQuestion.AfterStop) ---

    static WorkspaceManager WithManager(WorkspaceManager manager)
    {
        manager.SetManagerSession(new ManagerRecord("mgr", new DateOnly(2026, 11, 27)));
        return manager;
    }

    const string Reply = ",\"last_assistant_message\":\"No, nothing reached the Inbox.\\nHere is why...\"";

    [Fact]
    public void Manager_reply_to_the_users_message_goes_on_the_manager_line()
    {
        var manager = WithManager(Started());

        ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"does the inbox show your answer?\"");
        var answer = ManagerHook(manager, "Stop", extra: Reply);

        Assert.Equal("", answer);
        Assert.Equal("No, nothing reached the Inbox.", manager.State.Manager!.Answer);
        Assert.NotNull(manager.State.Manager.AnsweredAt);
        Assert.False(manager.State.Manager.Replying);
    }

    [Fact]
    public void Manager_reply_to_a_deskbar_wake_asks_for_nothing()
    {
        var manager = WithManager(Started());

        ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"Deskbar wake. Since your last look:\"");
        ManagerHook(manager, "Stop", extra: Reply);

        Assert.Null(manager.State.Manager!.Answer);
    }

    [Fact]
    public void Manager_reply_written_with_its_window_in_front_asks_for_nothing()
    {
        var manager = WithManager(Started());

        ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"and now?\"");
        ManagerHook(manager, "Stop", extra: Reply, inFront: true);

        Assert.Null(manager.State.Manager!.Answer);
        Assert.False(manager.State.Manager.Replying);
    }

    [Fact]
    public void Stop_from_another_session_in_the_manager_folder_asks_for_nothing()
    {
        var manager = WithManager(Started());

        ManagerHook(manager, "UserPromptSubmit", extra: ",\"prompt\":\"and now?\"");
        ManagerHook(manager, "Stop", session: "someone-else", extra: Reply);

        Assert.Null(manager.State.Manager!.Answer);
        Assert.True(manager.State.Manager.Replying);
    }

    [Fact]
    public void Prompt_from_another_session_in_the_manager_folder_leaves_the_question()
    {
        var manager = WithOpenQuestion(Started());

        ManagerHook(manager, "UserPromptSubmit", session: "someone-else", extra: ",\"prompt\":\"yes\"");

        Assert.Equal("Which first?", manager.State.Manager!.Question);
    }

    [Fact]
    public void Manager_session_is_not_marked_attended()
    {
        var manager = Started();

        ManagerHook(manager, "SessionStart");
        ManagerHook(manager, "UserPromptSubmit");

        Assert.False(tasks.WasAttended("mgr"));
    }

    // --- a session in a temp folder is a throwaway, offered no task (task 98a6378a, ThrowawayFolder) ---

    const string ProbeDir = @"C:\Temp\probe-hook";

    // A hook run from `from`, against a control whose Throwaway says yes for ProbeDir and below, as the app's says for
    // the real temp folder.
    string ProbeHook(WorkspaceManager manager, string hookEvent, string session = "probe", string? source = "startup", string from = ProbeDir,
        string extra = "") =>
        new RemoteControl(manager, tasks: tasks, longPath: LongPath,
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    Throwaway = folder => ThrowawayFolder.Is(folder, @"C:\Temp", @"C:\Users\me", LongPath),
                })
            .Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", from,
                "--json", HookOf(hookEvent, session, source, extra)]).Output;

    // Review of the branch: a /clear in a temp folder starts a NEW session id that holds no task yet. The throwaway check
    // must come after JoinAfterClear, or the task stays behind on the replaced id and the fresh conversation hears nothing.
    [Fact]
    public void Throwaway_folder_clear_still_moves_the_task_to_the_new_session()
    {
        var manager = Started();
        tasks.Create("Card probe", Maybe<Guid>.None, tasks.NewSession("probe", ProbeDir));

        ProbeHook(manager, "SessionEnd", source: null, extra: ",\"reason\":\"clear\"");
        var briefing = ProbeHook(manager, "SessionStart", session: "probe2", source: "clear");

        Assert.Contains("Card probe", briefing);
        Assert.True(tasks.Board.TaskOf("probe2").HasValue);
        Assert.True(tasks.WasAttended("probe2"));
    }

    // The probe of 2026-11-28 read "This session has no task yet ... create one", made "echo hi marker.txt", and was then
    // resumed and nudged on it. Now it reads nothing, and is never marked attended, so the keeper never adopts it.
    [Fact]
    public void Throwaway_session_gets_no_offer_no_reminder_and_is_not_attended()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        Assert.Equal("", ProbeHook(manager, "SessionStart"));
        Assert.Equal("", ProbeHook(manager, "UserPromptSubmit"));
        Assert.False(tasks.WasAttended("probe"));
    }

    // A probe that made a task on purpose is an ordinary session from then on: it hears its task on every prompt.
    [Fact]
    public void Throwaway_session_that_holds_a_task_keeps_its_task_events()
    {
        var manager = Started();
        tasks.Create("Card probe", Maybe<Guid>.None, tasks.NewSession("probe", ProbeDir));

        Assert.Contains("Card probe", ProbeHook(manager, "UserPromptSubmit"));
        Assert.True(tasks.WasAttended("probe"));
    }

    // The same control, a session outside the temp folder: offered tasks as always.
    [Fact]
    public void Session_outside_the_temp_folder_is_still_offered_tasks()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        Assert.Contains("task new", ProbeHook(manager, "SessionStart", session: "real", from: Repo));
        Assert.True(tasks.WasAttended("real"));
    }

    // --- a session this PC runs for the paired PC (remote sessions step 4, TaskSessionCommands.Hosted) ---

    const string HostedId = "abcd1234-1111-2222-3333-444444444444";

    // What the gate handed to Hosted, in order; the fake answers Pending for the hosted id and None for every other.
    readonly List<HostedCaller> carried = [];
    static readonly ControlReply PendingReply = new(ControlReply.Pending, "ticket 3000");

    RemoteControl HostingControl(WorkspaceManager manager) =>
        new(manager, tasks: tasks, longPath: LongPath,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                Hosted = caller =>
                {
                    carried.Add(caller);
                    return caller.SessionId == HostedId ? PendingReply : Maybe<ControlReply>.None;
                },
                ProxyWait = ticket => new ControlReply(ControlReply.Ok, $"answered {ticket}"),
            });

    ControlReply HostedHook(WorkspaceManager manager, string hookEvent, string session) =>
        HostingControl(manager).Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo,
            "--json", HookOf(hookEvent, session, "startup", "")]);

    // Its hooks go to the paired PC: the caller gets Pending, and nothing here runs (no offer, not attended, no task).
    [Fact]
    public void Hosted_session_hooks_are_carried_to_the_paired_pc()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        Assert.Equal(PendingReply, HostedHook(manager, "SessionStart", HostedId));
        Assert.Equal(PendingReply, HostedHook(manager, "Stop", HostedId));
        Assert.False(tasks.WasAttended(HostedId));
        var hook = carried.First(c => c.SessionId == HostedId);
        Assert.True(hook.Hook);
        Assert.Equal("claude-hook", hook.Args[0]);
        Assert.Contains("--json", hook.Args);
        // Any other session on the same control is offered tasks as always.
        Assert.Contains("task new", HostedHook(manager, "SessionStart", "mine").Output);
    }

    // Its task commands go too, with --session or, for the forms without it, the caller's own session (--caller-session,
    // which the client appends and which no handler ever sees).
    [Fact]
    public void Hosted_session_task_commands_are_carried_and_the_caller_session_is_taken_off()
    {
        var manager = Started();
        var control = HostingControl(manager);

        var made = control.Execute(["task", "new", "Stray", "--session", HostedId, "--from", Repo]);
        var shown = control.Execute(["task", "list", "--from", Repo, ControlArguments.CallerSessionOption, HostedId]);
        var report = control.Execute(["report", "Broken", "--from", Repo, ControlArguments.CallerSessionOption, HostedId]);

        Assert.Equal(PendingReply, made);
        Assert.Equal(PendingReply, shown);
        Assert.Equal(PendingReply, report);
        Assert.Empty(tasks.Board.Tasks.Where(t => t.Title == "Stray"));
        Assert.All(carried, c => Assert.False(c.Hook));
        Assert.All(carried, c => Assert.DoesNotContain(ControlArguments.CallerSessionOption, c.Args));
        Assert.Equal(["task", "list", "--from", Repo], carried[1].Args);
    }

    // Its `project` and `goal` go too (Deskbar-reports #132 and #133): projects and goals are the paired PC's task list's,
    // and a project's workspaces are that PC's bar's. The bar's own verbs stay here.
    [Fact]
    public void Hosted_session_project_and_goal_commands_are_carried_and_bar_commands_are_not()
    {
        var manager = Started();
        var control = HostingControl(manager);

        var suggested = control.Execute(["project", "list", ControlArguments.CallerSessionOption, HostedId]);
        var goals = control.Execute(["goal", "list", ControlArguments.CallerSessionOption, HostedId]);
        var bar = control.Execute(["workspaces", ControlArguments.CallerSessionOption, HostedId]);

        Assert.Equal(PendingReply, suggested);
        Assert.Equal(PendingReply, goals);
        Assert.Equal(ControlReply.Ok, bar.ExitCode);
        Assert.Equal([["project", "list"], ["goal", "list"]], carried.Select(c => c.Args.ToArray()));
    }

    // A session this PC does not host runs here, its --caller-session taken off before the handler reads the words.
    [Fact]
    public void Own_session_task_commands_run_here_without_the_caller_session()
    {
        var manager = Started();
        var control = HostingControl(manager);

        var made = control.Execute(["task", "new", "Mine", "--session", "mine", "--from", Repo, ControlArguments.CallerSessionOption, "mine"]);

        Assert.Equal(ControlReply.Ok, made.ExitCode);
        Assert.Single(tasks.Board.Tasks.Where(t => t.Title == "Mine"));
    }

    // `proxy-wait <ticket>` is answered from the hosted calls (the app answers it before the dispatcher; this is the arm
    // every other caller reaches).
    [Fact]
    public void Proxy_wait_asks_the_hosted_calls()
    {
        var reply = HostingControl(Started()).Execute([ControlArguments.ProxyWaitVerb, "abc"]);

        Assert.Equal("answered abc", reply.Output);
    }

    // --- only the sessions Deskbar started get a task (task 00cf2ab1, AppState.ClaudeOwnSessionsOnly) ---

    // A BACKGROUND session's hook: its CLAUDE_JOB_DIR names the session's own short id (ClaudeHookEvent.Background).
    const string BackgroundId = "abcd1234-0000-0000-0000-000000000000";

    // One hook for an attended session the user started by hand (`background` false: no job folder) or for a `claude --bg`
    // job (background true), with the prompt a UserPromptSubmit carries.
    string HookedAs(WorkspaceManager manager, string hookEvent, string session = "s1", bool background = false, string? source = null, string? prompt = null)
    {
        var reply = Ran(manager, ["claude-hook", "--entry", "cli", "--attended", background ? "0" : "1", "--job", background ? @"C:\jobs\abcd1234" : "",
            "--from", Repo, "--json", HookOf(hookEvent, session, source,
                prompt is null ? "" : $",\"prompt\":{System.Text.Json.JsonSerializer.Serialize(prompt)}")]);
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        return reply.Output;
    }

    WorkspaceManager OwnOnly()
    {
        var manager = Started();
        Assert.True(manager.SetClaudeOwnSessionsOnly(true).IsSuccess);
        return manager;
    }

    [Fact]
    public void Own_sessions_only_is_off_by_default_and_a_hand_started_session_is_still_offered_tasks()
    {
        var manager = Started();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        Assert.False(manager.State.ClaudeOwnSessionsOnly);
        Assert.Contains("task new", HookedAs(manager, "SessionStart"));
        Assert.True(tasks.WasAttended("s1"));
        Assert.Contains("no task yet", HookedAs(manager, "UserPromptSubmit"));
    }

    [Fact]
    public void Own_sessions_only_leaves_a_hand_started_session_out_of_SessionStart_and_is_not_attended()
    {
        var manager = OwnOnly();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        Assert.Equal("", HookedAs(manager, "SessionStart"));
        Assert.False(tasks.WasAttended("s1"));
        Assert.True(tasks.Board.TaskOf("s1").HasNoValue);
    }

    [Fact]
    public void Own_sessions_only_still_briefs_a_background_session()
    {
        var manager = OwnOnly();
        tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar"));

        var briefing = HookedAs(manager, "SessionStart", session: BackgroundId, background: true);

        Assert.Contains("task new", briefing);
        Assert.True(tasks.WasAttended(BackgroundId));
    }

    [Fact]
    public void Own_sessions_only_still_briefs_a_hand_started_session_that_is_on_a_task()
    {
        var manager = OwnOnly();
        tasks.Create("Card work", Maybe<Guid>.None, tasks.NewSession("s1", Repo));

        var briefing = HookedAs(manager, "SessionStart");

        Assert.Contains("Your task is", briefing);
        Assert.Contains("Card work", briefing);
        Assert.True(tasks.WasAttended("s1"));
    }

    [Fact]
    public void Own_sessions_only_gives_a_hand_started_prompt_no_reminder_and_no_attended_mark()
    {
        var manager = OwnOnly();

        Assert.Equal("", HookedAs(manager, "UserPromptSubmit", prompt: "fix the failing build"));
        Assert.False(tasks.WasAttended("s1"));
    }

    // The plan line is a setting of its own that does not touch tasks, so a typed writing-plans command still hears it.
    [Fact]
    public void Own_sessions_only_keeps_the_plan_line_for_a_typed_writing_plans_command()
    {
        var manager = OwnOnly();

        Assert.Equal(PlanExecution.Text, HookedAs(manager, "UserPromptSubmit", prompt: "/superpowers:writing-plans the bar"));
        Assert.False(tasks.WasAttended("s1"));
    }

    // A session Deskbar opens in a terminal is interactive: it missed the start briefing at its SessionStart (left out),
    // and gets it with its first prompt, which is Deskbar's own, together with the reminder line.
    [Fact]
    public void Own_sessions_only_gives_a_terminal_start_the_briefing_it_missed_with_its_first_prompt()
    {
        var manager = OwnOnly();
        var task = tasks.AddNote("Card work", IdOf(manager, "Deskbar")).Value;

        Assert.Equal("", HookedAs(manager, "SessionStart", session: "term1"));
        var reply = HookedAs(manager, "UserPromptSubmit", session: "term1", prompt: ClaudeStart.TerminalJoin(task.Id));

        Assert.Contains("Deskbar keeps the user's task list", reply);
        Assert.Contains("task join", reply);
        Assert.Contains("no task yet", reply);
        Assert.True(tasks.WasAttended("term1"));
        Assert.True(reply.IndexOf("Deskbar keeps the user's task list", StringComparison.Ordinal) < reply.IndexOf("no task yet", StringComparison.Ordinal));
    }

    // Once the user closes the task a hand-started session took by itself, it is left out again: it is not told to make a
    // new task for new work (IsThrowaway asks "no task ever", this asks "no task now").
    [Fact]
    public void Own_sessions_only_leaves_a_hand_started_session_out_again_once_its_task_is_closed()
    {
        var manager = OwnOnly();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Assert.Contains("Tasks board", HookedAs(manager, "UserPromptSubmit"));
        Assert.True(tasks.Close(Titled("Tasks board").Id, stoppingClaude: true).IsSuccess);

        Assert.Equal("", HookedAs(manager, "UserPromptSubmit", prompt: "carry on"));
    }

    // Closing a hand-started session's task is how the user takes it off the list: a VS Code window that comes back (a
    // resume) does not reopen it. With the setting off it does (A_resumed_session_reopens_its_closed_task).
    [Fact]
    public void Own_sessions_only_does_not_reopen_a_closed_task_for_a_hand_started_resume()
    {
        var manager = OwnOnly();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Assert.True(tasks.Close(Titled("Tasks board").Id, stoppingClaude: true).IsSuccess);
        HookedAs(manager, "SessionEnd");

        Assert.Equal("", HookedAs(manager, "SessionStart", source: "resume"));

        Assert.Equal(TaskStatus.Closed, Titled("Tasks board").Status);
        Assert.True(tasks.Board.TaskOf("s1").HasNoValue);
        Assert.False(tasks.WasAttended("s1"));
    }

    // ... but Deskbar's own resume is a background job, which reopens it as before.
    [Fact]
    public void Own_sessions_only_still_reopens_a_closed_task_for_a_background_resume()
    {
        var manager = OwnOnly();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, BackgroundId, Repo, "new", "Tasks board");
        Assert.True(tasks.Close(Titled("Tasks board").Id, stoppingClaude: true).IsSuccess);
        HookedAs(manager, "SessionEnd", session: BackgroundId, background: true);

        Assert.Contains("resuming this session reopened it", HookedAs(manager, "SessionStart", session: BackgroundId, background: true, source: "resume"));

        Assert.Equal(TaskStatus.InProgress, Titled("Tasks board").Status);
    }

    [Fact]
    public void Own_sessions_only_is_in_effect_only_while_sessions_keep_tasks()
    {
        var manager = OwnOnly();
        Assert.True(manager.State.ClaudeOwnSessionsOnlyInEffect);

        Assert.True(manager.SetClaudeTasks(false).IsSuccess);
        Assert.True(manager.State.ClaudeOwnSessionsOnly);
        Assert.False(manager.State.ClaudeOwnSessionsOnlyInEffect);
        Assert.True(manager.SetClaudeTasks(true).IsSuccess);
        Assert.True(manager.State.ClaudeOwnSessionsOnlyInEffect);
    }

    [Fact]
    public void Own_sessions_only_is_off_in_a_state_without_the_key_and_survives_a_save()
    {
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>("{}")!.ClaudeOwnSessionsOnly);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(
            System.Text.Json.JsonSerializer.Serialize(OwnOnly().State))!.ClaudeOwnSessionsOnly);
    }

    [Fact]
    public void Claude_own_sessions_only_turns_the_setting_on_and_off()
    {
        var manager = Started();

        var on = Run(manager, "claude-own-sessions-only", "on");
        Assert.Equal(ControlReply.Ok, on.ExitCode);
        Assert.True(manager.State.ClaudeOwnSessionsOnly);
        Assert.Contains("\"claudeOwnSessionsOnly\": \"on\"", on.Output);
        Assert.Contains("\"inEffect\": true", on.Output);

        Assert.Equal(ControlReply.Failed, Run(manager, "claude-own-sessions-only", "maybe").ExitCode);
        Assert.True(manager.State.ClaudeOwnSessionsOnly);

        var off = Run(manager, "claude-own-sessions-only", "off");
        Assert.Equal(ControlReply.Ok, off.ExitCode);
        Assert.False(manager.State.ClaudeOwnSessionsOnly);
        Assert.Contains("\"claudeOwnSessionsOnly\": \"off\"", off.Output);

        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-own-sessions-only");
    }

    // Deskbar task 07485e7f: the twin of Manage's "Let Claude shorten a long title you typed" box. Off by default.
    [Fact]
    public void Claude_shorten_titles_turns_the_setting_on_and_off()
    {
        var manager = Started();
        Assert.False(manager.State.ClaudeShortensTitles);
        Assert.Contains("\"claudeShortensTitles\": \"off\"", Run(manager, "claude-shorten-titles", "status").Output);

        var on = Run(manager, "claude-shorten-titles", "on");
        Assert.Equal(ControlReply.Ok, on.ExitCode);
        Assert.True(manager.State.ClaudeShortensTitles);
        Assert.Contains("\"claudeShortensTitles\": \"on\"", on.Output);
        Assert.Contains("\"inEffect\": true", on.Output);

        Assert.Equal(ControlReply.Failed, Run(manager, "claude-shorten-titles", "maybe").ExitCode);
        Assert.True(manager.State.ClaudeShortensTitles);

        var off = Run(manager, "claude-shorten-titles", "off");
        Assert.Equal(ControlReply.Ok, off.ExitCode);
        Assert.False(manager.State.ClaudeShortensTitles);
        Assert.Contains("\"claudeShortensTitles\": \"off\"", off.Output);

        Assert.Contains(ControlUsage.All, c => c.Verb == "claude-shorten-titles");
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>("{}")!.ClaudeShortensTitles);
    }

    // The waiting Stop hook registers a waiter for the manager too (event wakes, docs/superpowers/specs/2026-11-25-manager-
    // event-wakes-design.md): Deskbar's wake of a running, idle manager goes into its inbox, as a comment goes to a task's.
    [Fact]
    public void Manager_gets_a_waiter_for_its_wakes()
    {
        try
        {
            var reply = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow),
                    taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                    {
                        ManagerFolder = ManagerDir,
                    })
                .Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", ManagerDir, "--json", HookOf("Stop", "mgr", null)]);

            Assert.StartsWith("mgr ", reply.Output);
            Assert.True(File.Exists(Path.Combine(InboxFolder, "mgr.gen")));
        }
        finally
        {
            if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true);
        }
    }

    // Deskbar task a550456f: from its second day an assistant is a cleared conversation in yesterday's job, so its id is not
    // the one its job folder is named after. Its Stop must still register the waiter, or a message written to it while it is
    // busy stays in its inbox. A `claude -p` from its Bash inherits the job folder under an id the job does not name: no waiter.
    [Theory]
    [InlineData("cleared", "cleared", null, true)]       // the job's file names it (a /clear the user typed)
    [InlineData("cleared", null, "cleared", true)]       // the assistant's record names it
    [InlineData("nested", "cleared", "cleared", false)]
    [InlineData("cleared", null, null, false)]
    public void A_cleared_assistant_gets_a_waiter_and_a_nested_run_does_not(string session, string? inJobFile, string? inRecord, bool registers)
    {
        try
        {
            var manager = Started();
            if (inRecord is not null) manager.SetManagerSession(new ManagerRecord(inRecord, new DateOnly(2026, 12, 29), ResumeId: "884c127f-0000-0000-0000-000000000000"));
            var reply = new RemoteControl(manager, tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow),
                    taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                    {
                        ManagerFolder = ManagerDir,
                        JobConversation = job => job == @"C:\jobs\884c127f" && inJobFile is not null ? inJobFile : Maybe<string>.None,
                    })
                .Execute(["claude-wait", "--entry", "cli", "--attended", "0", "--job", @"C:\jobs\884c127f\", "--from", ManagerDir,
                    "--json", HookOf("Stop", session, null)]);

            Assert.Equal(registers, reply.Output.StartsWith($"{session} ", StringComparison.Ordinal));
            Assert.Equal(registers, File.Exists(Path.Combine(InboxFolder, $"{session}.gen")));
        }
        finally
        {
            if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true);
        }
    }

    // Deskbar task 5d29f42c: /clear typed in a task's background session. Its hooks carry the job folder of the cleared
    // conversation; the new one takes its place on the task and its Stop registers a waiter, so a comment written while it
    // is busy is read. A `claude -p` from its Bash carries the same folder under an id the job does not name.
    [Fact]
    public void A_task_session_cleared_with_clear_keeps_its_task_and_gets_a_waiter()
    {
        try
        {
            var first = "884c127f-0000-0000-0000-000000000000";
            var running = first;
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow),
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    ManagerFolder = ManagerDir,
                    JobConversation = job => job == @"C:\jobs\884c127f" ? running : Maybe<string>.None,
                });
            ControlReply Hook(string verb, string json) =>
                control.Execute([verb, "--entry", "cli", "--attended", "0", "--job", @"C:\jobs\884c127f", "--from", Repo, "--json", json]);
            var task = tasks.Create("Cleared", Maybe<Guid>.None, tasks.NewSession(first, Repo)).Value;

            Hook("claude-hook", """{"hook_event_name":"SessionEnd","session_id":"884c127f-0000-0000-0000-000000000000","reason":"clear"}""");
            running = "cleared";
            Hook("claude-hook", HookOf("SessionStart", "cleared", "clear"));

            Assert.Equal(task.Id, tasks.Board.TaskOf("cleared").Value.Id);
            Assert.StartsWith("cleared ", Hook("claude-wait", HookOf("Stop", "cleared", null)).Output);
            Assert.Equal("", Hook("claude-wait", HookOf("Stop", "nested", null)).Output);
            Hook("claude-hook", HookOf("UserPromptSubmit", "nested", null));
            Assert.False(tasks.WasAttended("nested"));

            // A second /clear, its SessionEnd read only once the job's file names the third conversation.
            running = "third";
            Hook("claude-hook", """{"hook_event_name":"SessionEnd","session_id":"cleared","reason":"clear"}""");
            Hook("claude-hook", HookOf("SessionStart", "third", "clear"));
            Assert.Equal(task.Id, tasks.Board.TaskOf("third").Value.Id);
        }
        finally
        {
            if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true);
        }
    }

    // The same session run for a paired PC: that PC cannot read the job's file here, so the hook goes with --job named
    // after the conversation, and the book is told which job was cleared.
    [Fact]
    public void A_cleared_hosted_sessions_hook_reaches_the_paired_pc_as_its_own_jobs()
    {
        var id = "f7e74a86-0000-0000-0000-000000000000";
        var sent = new List<HostedCaller>();
        new RemoteControl(Started(), tasks: tasks, longPath: LongPath,
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    ManagerFolder = ManagerDir,
                    JobConversation = _ => id,
                    Hosted = caller =>
                    {
                        sent.Add(caller);
                        return new ControlReply(ControlReply.Ok, "");
                    },
                })
            .Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", @"C:\jobs\884c127f\", "--from", Repo,
                "--json", HookOf("SessionStart", id, "clear")]);

        var call = Assert.Single(sent);
        Assert.Equal("884c127f", call.ClearedJob.Value);
        var carried = ControlArguments.ParseClaudeHook(call.Args.Skip(1).ToList()).Value;
        Assert.False(ClaudeHookEvent.Parse(carried.Json!, carried.Entrypoint, carried.Attended, carried.Job).Value.Headless);
    }

    // Final review, item 14: the hook scripts are rewritten by whichever Deskbar starts last, so a newer script can pass
    // an option an older running copy does not know. It is skipped with its value, and the hook still works.
    [Fact]
    public void An_unknown_option_from_a_newer_hook_script_is_skipped()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        var reply = Ran(manager, "claude-hook", "--entry", "claude-vscode", "--newer", "x", "--attended", "1", "--empty", "",
            "--from", Repo, "--flag-without-value", "--json", HookOf("SessionStart", "s1", "startup"));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(tasks.WasAttended("s1"));
        // A word that is no option at all is still refused, and so is a missing --json.
        Assert.True(ControlArguments.ParseClaudeHook(["stray", "--json", "{}"]).IsFailure);
        Assert.True(ControlArguments.ParseClaudeHook(["--newer", "x"]).IsFailure);
        Assert.Equal("{}", ControlArguments.ParseClaudeHook(["--newer", "--json", "{}"]).Value.Json);
    }

    // --- claude-wait: a session's comment waiter registers (plan 2026-11-24-comment-wakes-session, Task 3) ------------

    string InboxFolder { get; } = Path.Combine(Path.GetTempPath(), "deskbar-wait-" + Guid.NewGuid().ToString("N"));

    ControlReply Waited(WorkspaceManager manager, string session, string attended = "1") =>
        new RemoteControl(manager, tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow))
            .Execute(["claude-wait", "--entry", "claude-vscode", "--attended", attended, "--from", Repo, "--json", HookOf("Stop", session, null)]);

    // Task 40820b17: the waiter's client stamps --asked with its first ask. An ask older than the waiter registered since
    // gets no answer (the script then exits 0 and the newer waiter keeps the inbox); a fresh one registers as usual.
    [Fact]
    public void Claude_wait_refuses_an_ask_older_than_the_last_waiter()
    {
        try
        {
            var before = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds().ToString();
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow));
            ControlReply Ask(string asked) =>
                control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", "s1", null), "--asked", asked]);

            var first = Ask(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
            var gen = File.ReadAllText(Path.Combine(InboxFolder, "s1.gen")).Trim();
            var late = Ask(before);

            Assert.StartsWith("s1 ", first.Output);
            Assert.Equal(string.Empty, late.Output.Trim());
            Assert.Equal(gen, File.ReadAllText(Path.Combine(InboxFolder, "s1.gen")).Trim());
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Deskbar task 2a40fdf5: the client stamps every attempt with --sent. An attempt Deskbar reaches only after the client
    // stopped waiting for its answer registers nothing AND retires the waiter on the books (the previous turn's, whose
    // gen file outlived it), so the session reads as lapsed instead of trusting an inbox nobody reads. One in time
    // registers as usual.
    [Fact]
    public void Claude_wait_refuses_an_attempt_its_client_stopped_waiting_for_and_retires_the_old_waiter()
    {
        try
        {
            var inbox = new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow);
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: inbox);
            ControlReply Ask(DateTimeOffset sent) =>
                control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", "s1", null),
                    "--sent", sent.ToUnixTimeMilliseconds().ToString()]);

            var inTime = Ask(DateTimeOffset.UtcNow);
            Assert.StartsWith("s1 ", inTime.Output);
            Assert.False(inbox.Lapsed("s1"));

            var late = Ask(DateTimeOffset.UtcNow - CommentInbox.LateAfter - TimeSpan.FromSeconds(5));

            Assert.Equal(string.Empty, late.Output.Trim());
            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.gen")));
            Assert.True(inbox.Lapsed("s1"));
            Assert.Equal(1797190028300L, ControlArguments.ParseClaudeHook(["--sent", "1797190028300", "--json", "{}"]).Value.Sent);
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // The waiter script reads three lines: the inbox it watches, the gen file it checks, and its own generation.
    [Fact]
    // Final review, C1 and I2: ONE line of ASCII, the session id and the generation. The script builds the two paths
    // itself from its own folder (%~dp0), because a path read back through `set /p` or `for /f` comes out garbled when it
    // holds a letter outside ASCII, and the client's LF line endings broke `set /p`.
    public void Claude_wait_answers_the_session_and_its_generation()
    {
        try
        {
            var words = Waited(Started(), "s1").Output.Trim().Split(' ');

            Assert.Equal(2, words.Length);
            Assert.Equal("s1", words[0]);
            Assert.Equal(File.ReadAllText(Path.Combine(InboxFolder, "s1.gen")).Trim(), words[1]);
            Assert.All(Waited(Started(), "s1").Output, c => Assert.True(c < 128));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Task adccefa9: the client's --claude goes into the session's .claude file, and the gen file and the answer the script
    // reads are what they always were.
    [Fact]
    public void Claude_wait_records_the_waiters_claude_process()
    {
        try
        {
            var reply = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow))
                .Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", "s1", null),
                    "--claude", "4321:1764600000000"]);

            Assert.Equal($"s1 {File.ReadAllText(Path.Combine(InboxFolder, "s1.gen"))}", reply.Output.Trim());
            Assert.Equal("4321:1764600000000", File.ReadAllText(Path.Combine(InboxFolder, "s1.claude")));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // --- a new process retires the session's old waiter (task 36c683c2) -----------------------------------------------
    //
    // Claude Code restarted every background session at once on 2026-12-01 (02:36 local), and each session's waiter from
    // its last turn lived on as an orphan that Deskbar still counted as alive: the manager's claimed the next wake and the
    // user's page messages after it went into an inbox nothing read. The SessionStart of a new process now retires it.

    // A waiter registered by a Stop for `session`, then a SessionStart of `source` (null: the field left out) for
    // `started` (the same session unless said), against one control and one inbox; true when the waiter survives.
    // `starter` is the client's arguments before --from: an attended VS Code session unless said.
    bool WaiterSurvives(string? source, string[]? starter = null, string session = "s1", string? started = null)
    {
        try
        {
            var inbox = new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow);
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: inbox);
            control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", session, null)]);
            Assert.False(inbox.Lapsed(session));
            var reply = control.Execute(["claude-hook", .. starter ?? ["--entry", "claude-vscode", "--attended", "1"], "--from", Repo,
                "--json", HookOf("SessionStart", started ?? session, source)]);
            Assert.Equal(ControlReply.Ok, reply.ExitCode);
            return !inbox.Lapsed(session);
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A new process: a resume from a terminal, a startup, or a SessionStart that names no source. Each leaves the old
    // waiter an orphan, so it is retired.
    [Theory]
    [InlineData("resume")]
    [InlineData("startup")]
    [InlineData(null)]
    public void A_new_process_retires_the_sessions_old_waiter(string? source) =>
        Assert.False(WaiterSurvives(source));

    // The incident's own case: Claude Code restarting a BACKGROUND session, whose hooks run with ATTENDED=0 and the
    // session's own job folder (named after the id's first 8 characters), so it is not headless and its waiter goes.
    [Fact]
    public void Claude_Code_restarting_a_background_session_retires_its_old_waiter() =>
        Assert.False(WaiterSurvives("resume", ["--entry", "cli", "--attended", "0", "--job", @"C:\jobs\884c127f"],
            session: "884c127f-0000-4000-8000-000000000001"));

    // A compaction and a /clear happen inside the process whose waiter is still the live one, and a fork starts under a
    // new id; an unknown source is not assumed to be a new process. The waiter stays for each.
    [Theory]
    [InlineData("compact")]
    [InlineData("clear")]
    [InlineData("fork")]
    [InlineData("something-new")]
    public void An_in_process_or_unknown_start_keeps_the_live_waiter(string source) =>
        Assert.True(WaiterSurvives(source));

    // --- the waiter at a session's start (task 9884f7ec) ---------------------------------------------------------------
    //
    // A click resumed task 4a2aae40's session in a terminal with no message on 2026-12-05; no turn ran, so no waiter
    // started, and the user's Reevaluate and comments sat in its inbox. The waiter now registers on SessionStart too, and
    // the same start's task hook, which retires an old process's waiter, may reach Deskbar before or after it.

    // The start's two hooks, in the order given, for one session; true when the session has a live waiter afterwards.
    bool StartLeavesAWaiter(string? source, bool waiterFirst)
    {
        try
        {
            var inbox = new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow);
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: inbox);
            // The old process's waiter, from its last turn's Stop.
            control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", "s1", null)]);
            ControlReply Wait() =>
                control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", "s1", source)]);
            ControlReply Hook() =>
                control.Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", "s1", source)]);
            if (waiterFirst) { Wait(); Hook(); }
            else { Hook(); Wait(); }
            return !inbox.Lapsed("s1");
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Either order leaves the new process its waiter: retired first, the registration after it writes a new one; registered
    // first, the task hook leaves the fresh one alone.
    [Theory]
    [InlineData("resume", true)]
    [InlineData("resume", false)]
    [InlineData("startup", true)]
    [InlineData("startup", false)]
    [InlineData(null, true)]
    public void A_start_leaves_the_new_process_a_waiter(string? source, bool waiterFirst) =>
        Assert.True(StartLeavesAWaiter(source, waiterFirst));

    // The start waiter answers the script as a Stop's does, for a new process and a new session id in a running one.
    [Theory]
    [InlineData("startup")]
    [InlineData("resume")]
    [InlineData("clear")]
    [InlineData("fork")]
    public void Claude_wait_registers_on_a_start(string source)
    {
        try
        {
            var reply = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow))
                .Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", "s1", source)]);

            Assert.StartsWith("s1 ", reply.Output);
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A compaction runs inside a turn, where a waiter would hand the inbox over mid-turn; an unknown source is not assumed
    // to be a start. Neither registers, so the waiter of the turn's Stop is still the one that counts.
    [Theory]
    [InlineData("compact")]
    [InlineData("something-new")]
    public void Claude_wait_does_not_register_on_a_compaction(string source)
    {
        try
        {
            var inbox = new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow);
            var reply = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: inbox)
                .Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", "s1", source)]);

            Assert.Equal(string.Empty, reply.Output.Trim());
            Assert.True(inbox.Lapsed("s1"));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A headless resume (`claude -p --resume`, Deskbar's cold compaction among them) never takes the waiter away.
    [Fact]
    public void A_headless_resume_keeps_the_waiter() =>
        Assert.True(WaiterSurvives("resume", ["--entry", "sdk-cli", "--attended", "0"]));

    // Another session's start leaves this session's waiter alone.
    [Fact]
    public void Another_sessions_start_keeps_the_waiter() =>
        Assert.True(WaiterSurvives("resume", started: "s2"));

    // The orphan's claim signature is the gen file: retiring removes it, and the waiter script exits once it is gone.
    [Fact]
    public void Retiring_on_a_new_process_removes_the_gen_file_the_orphan_watches()
    {
        try
        {
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow));
            control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", "s1", null)]);
            Assert.True(File.Exists(Path.Combine(InboxFolder, "s1.gen")));

            control.Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", "s1", "resume")]);

            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.gen")));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Task 26b050e2 (review finding 2 of task 36c683c2): the old process's last Stop reached a busy pipe only after the new
    // process's start retired its waiter. That late ask, its Claude already gone and so no process recorded, used to bring
    // the orphan back. It is refused now, while the start's own waiter, asked a moment before the retire, still registers.
    [Fact]
    public void A_late_stop_from_the_replaced_process_does_not_revive_its_waiter()
    {
        try
        {
            var inbox = new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow);
            var control = new RemoteControl(Started(), tasks: tasks, longPath: LongPath, inbox: inbox);
            var asked = DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds().ToString();
            ControlReply Wait(string hookEvent, string? source) =>
                control.Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf(hookEvent, "s1", source), "--asked", asked]);

            control.Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", "s1", "resume")]);
            var late = Wait("Stop", null);

            Assert.Equal(string.Empty, late.Output.Trim());
            Assert.True(inbox.Lapsed("s1"));

            Assert.StartsWith("s1 ", Wait("SessionStart", "resume").Output);
            Assert.False(inbox.Lapsed("s1"));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // --- claude-mail: a comment reaches a working session at its next step (task 7bd78518) ----------------------------
    //
    // The mail script claims the session's mid-turn file by moving it into a folder of its own (ClaudeSkill.MailScript)
    // and calls claude-mail with the folder's name. These tests write the claim as the script leaves it:
    // <session>.mail-<n>-<n>\mail.md in the inbox folder.

    const string Claim = "s1.mail-12-34";

    ControlReply Mailed(WorkspaceManager manager, string session = "s1", string attended = "1", string extra = "", string claim = Claim,
        string from = Repo) =>
        new RemoteControl(manager, tasks: tasks, longPath: LongPath, inbox: MailInbox())
            .Execute(["claude-mail", "--entry", "claude-vscode", "--attended", attended, "--from", from, "--claimed", claim, "--json",
                HookOf("PostToolUse", session, null, ",\"tool_name\":\"Bash\"" + extra)]);

    CommentInbox MailInbox() => new(InboxFolder, () => DateTimeOffset.UtcNow);

    // A claim as the script leaves it: its folder, with the words in mail.md.
    string Claimed(string text, string claim = Claim)
    {
        var folder = Directory.CreateDirectory(Path.Combine(InboxFolder, claim)).FullName;
        var path = Path.Combine(folder, "mail.md");
        File.WriteAllText(path, text);
        return path;
    }

    static string ContextOf(ControlReply reply)
    {
        using var json = System.Text.Json.JsonDocument.Parse(reply.Output);
        var output = json.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PostToolUse", output.GetProperty("hookEventName").GetString());
        return output.GetProperty("additionalContext").GetString()!;
    }

    // The claimed comments are printed as the hook's additionalContext, which Claude Code hands the model right after the
    // tool's result. Two comments posted in a row arrive together, as the waiter hands them. Deskbar leaves the claim on
    // disk: the script removes it once it has the answer, so a reply lost on the way never loses the comment.
    [Fact]
    public void Claude_mail_hands_the_claimed_comments_over_as_additional_context()
    {
        try
        {
            var claim = Claimed("Deskbar: the user commented: why did you continue?\n\nDeskbar: the user commented: what did you choose?\n");

            var context = ContextOf(Mailed(Started()));

            Assert.Contains("why did you continue?", context);
            Assert.Contains("what did you choose?", context);
            Assert.True(File.Exists(claim));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Letters outside ASCII travel escaped, so cmd's code page cannot garble them on the way to Claude Code.
    [Fact]
    public void Claude_mail_answers_in_ascii()
    {
        try
        {
            Claimed("Deskbar: the user commented: მირჩიე — ok");

            var reply = Mailed(Started());

            Assert.All(reply.Output, c => Assert.True(c < 128));
            Assert.Contains("მირჩიე — ok", ContextOf(reply));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A claim that is gone, empty, another session's, or a name that climbs out of the folder: nothing printed, so the
    // tool's result reaches the session as it is.
    [Fact]
    public void Claude_mail_prints_nothing_for_a_missing_or_foreign_claim()
    {
        try
        {
            Assert.Equal("", Mailed(Started()).Output);
            Claimed("   \n");
            Assert.Equal("", Mailed(Started()).Output);
            Claimed("Deskbar: the user commented: hi", claim: "s2.mail-1-2");
            Assert.Equal("", Mailed(Started(), claim: "s2.mail-1-2").Output);
            Assert.Equal("", Mailed(Started(), claim: "..\\s2.mail-1-2").Output);
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A subagent's tool call (agent_id, of any shape) gets nothing: the helper's context is not the conversation the user
    // talks to. The script then puts the comment back for the session.
    [Theory]
    [InlineData("a2ec567146f0173aa")]
    [InlineData("not a file name/..")]
    public void Claude_mail_gives_a_subagents_call_nothing(string agent)
    {
        try
        {
            Claimed("Deskbar: the user commented: stop");

            Assert.Equal("", Mailed(Started(), extra: $",\"agent_id\":{System.Text.Json.JsonSerializer.Serialize(agent)}").Output);
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A headless run: nothing, as claude-wait gives it nothing.
    [Fact]
    public void Claude_mail_prints_nothing_for_a_headless_session()
    {
        try
        {
            Claimed("Deskbar: the user commented: hi");

            Assert.Equal("", Mailed(Started(), attended: "0").Output);
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A mid-turn comment goes into the session's mid-turn file, which the waiter never reads, while no waiter registered
    // since the turn began; once one has (the turn ended), it goes into the inbox like any other.
    [Fact]
    public void A_mid_turn_comment_goes_to_its_own_file_until_a_waiter_registers()
    {
        try
        {
            var box = MailInbox();
            var began = DateTimeOffset.UtcNow;

            box.DeliverNow("s1", "Deskbar: the user commented: one", began);
            box.DeliverNow("s1", "Deskbar: the user commented: two", began);

            Assert.Equal("Deskbar: the user commented: one\n\nDeskbar: the user commented: two\n", File.ReadAllText(Path.Combine(InboxFolder, "s1.now.md")));
            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.md")));
            Assert.True(box.Waiting("s1"));

            box.Register("s1");
            box.DeliverNow("s1", "Deskbar: the user commented: three", began);

            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.now.md")));
            // Folded for the waiter, the words carry the echo request once (task 0a2ec478, WakeEcho); the mid-turn file did not.
            Assert.Equal($"Deskbar: the user commented: one\n\nDeskbar: the user commented: two\n\n{WakeEcho.Request}\n\nDeskbar: the user commented: three\n",
                File.ReadAllText(Path.Combine(InboxFolder, "s1.md")));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // At the turn's end the next waiter's registration gathers everything into the inbox, oldest first: what was there,
    // a claim a killed mail script left behind (its words and what it had moved in behind them), then the mid-turn file.
    [Fact]
    public void A_claim_left_behind_and_the_mid_turn_file_go_into_the_inbox_at_the_next_waiter()
    {
        try
        {
            var box = MailInbox();
            box.Deliver("s1", "Deskbar: a watch nudge");
            Claimed("Deskbar: the user commented: first\n");
            File.WriteAllText(Path.Combine(InboxFolder, Claim, "later.md"), "Deskbar: the user commented: second\n");
            File.WriteAllText(Path.Combine(InboxFolder, Claim, "reply.txt"), "");
            box.DeliverNow("s1", "Deskbar: the user commented: third", DateTimeOffset.UtcNow);

            Waited(Started(), "s1");

            Assert.Equal($"Deskbar: a watch nudge\n\n{WakeEcho.Request}\n\nDeskbar: the user commented: first\n\nDeskbar: the user commented: second\n\nDeskbar: the user commented: third\n",
                File.ReadAllText(Path.Combine(InboxFolder, "s1.md")));
            Assert.False(Directory.Exists(Path.Combine(InboxFolder, Claim)));
            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.now.md")));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A stranded retry takes the mid-turn file with the inbox: its turn ended with no registration to fold it.
    [Fact]
    public void Take_folds_the_mid_turn_file_in_first()
    {
        try
        {
            var box = MailInbox();
            box.DeliverNow("s1", "Deskbar: the user commented: one", DateTimeOffset.UtcNow);

            Assert.Equal("Deskbar: the user commented: one\n", box.Take("s1").GetValueOrDefault(""));
            Assert.False(box.Waiting("s1"));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A session that ends leaves no mid-turn file or claim behind.
    [Fact]
    public void Forget_takes_the_mid_turn_file_and_claims_too()
    {
        try
        {
            var box = MailInbox();
            box.DeliverNow("s1", "Deskbar: the user commented: one", DateTimeOffset.UtcNow);
            Claimed("Deskbar: the user commented: two");

            box.Forget("s1");

            Assert.Empty(Directory.EnumerateFileSystemEntries(InboxFolder));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // A headless run (`claude -p`, the SDK) gets no waiter: nobody would read a comment there.
    [Fact]
    public void Claude_wait_answers_nothing_for_a_headless_session() =>
        Assert.Equal("", Waited(Started(), "s1", attended: "0").Output);

    // A session that ends leaves no inbox or gen file behind.
    [Fact]
    public void A_session_end_forgets_its_inbox()
    {
        try
        {
            var manager = Started();
            Waited(manager, "s1");
            File.WriteAllText(Path.Combine(InboxFolder, "s1.md"), "unread");

            new RemoteControl(manager, tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow))
                .Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionEnd", "s1", null)]);

            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.md")));
            Assert.False(File.Exists(Path.Combine(InboxFolder, "s1.gen")));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // Final review, C2: a background session sends SessionEnd at the end of EVERY turn while it lives on (the board
    // ignores it for the same reason), so its inbox and gen file stay: its waiter keeps watching, and a comment waiting
    // there is not deleted.
    // A background session's id starts with its job folder's name (ClaudeHookEvent.OwnJob).
    const string Bg = "884c127f-9633-40eb-bed7-593800bca40f";

    [Fact]
    public void A_background_sessions_turn_end_keeps_its_inbox()
    {
        try
        {
            var manager = Started();
            Waited(manager, Bg);
            File.WriteAllText(Path.Combine(InboxFolder, Bg + ".md"), "unread");

            new RemoteControl(manager, tasks: tasks, longPath: LongPath, inbox: new CommentInbox(InboxFolder, () => DateTimeOffset.UtcNow))
                .Execute(["claude-hook", "--entry", "cli", "--attended", "0", "--job", @"C:\jobs\884c127f", "--from", Repo,
                    "--json", HookOf("SessionEnd", Bg, null)]);

            Assert.True(File.Exists(Path.Combine(InboxFolder, Bg + ".md")));
            Assert.True(File.Exists(Path.Combine(InboxFolder, Bg + ".gen")));
        }
        finally { if (Directory.Exists(InboxFolder)) Directory.Delete(InboxFolder, true); }
    }

    // The client hands claude-wait its stdin and stays silent when Deskbar is not running, as for claude-hook.
    [Fact]
    public void Claude_wait_reads_stdin_like_a_hook() =>
        Assert.Equal(["claude-wait", "--json", "{}"], ControlArguments.WithInput(["claude-wait"], () => "{}"));

    // --- the answer options of `task ask` (AnswerOptions) -----------------------------------------------------------
    //
    // The options are more lines of the ask's stdin text, after a line `--options`: free text never goes on cmd's command
    // line, so no `--option <text>` word exists. The client sends the whole text as the ask's one word.

    [Fact]
    public void An_ask_with_options_stores_them_and_writes_the_question_alone_into_the_thread()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        var reply = Said(manager, "s1", Repo, "ask", "Merge [PR 512](https://example.com/pull/512)?\n--options\nMerge it\nNot yet");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var task = Titled("Tasks board");
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal("Merge [PR 512](https://example.com/pull/512)?", task.Question.Value);
        Assert.Equal(["Merge it", "Not yet"], task.QuestionOptions);
        Assert.Equal("Merge [PR 512](https://example.com/pull/512)?", Assert.Single(task.Comments).Markdown);
        // A session that gave options has learned the form: its reply carries no options hint, only the end-turn line.
        Assert.DoesNotContain("hint", reply.Output);
        Assert.Equal(RemoteControl.EndTurnText, System.Text.Json.JsonDocument.Parse(reply.Output).RootElement.GetProperty("endTurn").GetString());
    }

    // Claude Code tells a background session to end with a report; after an ask that report only says the question again,
    // so every session ask's reply tells it to end the turn without one (RemoteControl.EndTurnText, task 102045ed).
    [Fact]
    public void Every_session_ask_tells_it_to_end_the_turn_without_a_report_and_other_forms_do_not()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        var plain = System.Text.Json.JsonDocument.Parse(Said(manager, "s1", Repo, "ask", "OK to merge?").Output).RootElement;

        Assert.Equal(RemoteControl.EndTurnText, plain.GetProperty("endTurn").GetString());
        Assert.Contains("no report", RemoteControl.EndTurnText);
        // Petre, 2026-12-05: "let a question be the last thing in the chat", so not even one short line after it.
        Assert.Contains("no closing reply at all", RemoteControl.EndTurnText);
        Assert.DoesNotContain("short line", RemoteControl.EndTurnText);
        // Petre, 2026-12-06 (task 0bcd325a): "tell the session that it's being worked with from the task board, so it
        // doesn't have to say it". The text names where the user reads, and that a reply Claude Code forces lands there too.
        Assert.StartsWith("The user works with you from Deskbar's task board, not from this terminal", RemoteControl.EndTurnText);
        Assert.Contains("right under the question", RemoteControl.EndTurnText);
        Assert.Contains("If Claude Code then asks you for a visible response anyway", RemoteControl.EndTurnText);
        Assert.DoesNotContain("endTurn", Said(manager, "s1", Repo, "status-line", "waiting for CI").Output);
        // A refused ask (five options) stores nothing and so ends nothing.
        Assert.DoesNotContain("endTurn", Said(manager, "s1", Repo, "ask", "Merge?\n--options\na\nb\nc\nd\ne").Output);
    }

    // The briefing has no room for the options, so the reply to an ask that gave none teaches them (RemoteControl.AskedReply).
    [Fact]
    public void An_ask_without_options_replies_with_a_hint_about_them_and_still_asks()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        var reply = Said(manager, "s1", Repo, "ask", "OK to merge?");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var json = System.Text.Json.JsonDocument.Parse(reply.Output).RootElement;
        Assert.Equal(RemoteControl.OptionsHint, json.GetProperty("hint").GetString());
        Assert.Contains("--options", RemoteControl.OptionsHint);
        Assert.Equal("OK to merge?", json.GetProperty("question").GetString());
        Assert.Equal(TaskStatus.WaitingOnYou, Titled("Tasks board").Status);
    }

    [Fact]
    public void A_refused_ask_carries_no_hint_and_other_forms_never_do()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        Assert.DoesNotContain("hint", Said(manager, "s1", Repo, "ask", "Merge?\n--options\na\nb\nc\nd\ne").Output);
        Assert.DoesNotContain("hint", Said(manager, "s1", Repo, "status-line", "waiting for CI").Output);
    }

    // Task bd2642d9: a choice asked as prose, "A: ... B (my pick): ...", gets a button per letter (AnswerOptions.Lettered),
    // and the reply still carries the hint, since the session did not give the options itself.
    [Fact]
    public void An_ask_listing_lettered_choices_gets_a_button_per_letter()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        var reply = Said(manager, "s1", Repo, "ask", "Pick A or B for the layout.\n\nA (my pick): split the last tile.\nB: balance the screens.");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(["A", "B"], Titled("Tasks board").QuestionOptions);
        Assert.Contains("hint", reply.Output);
    }

    [Fact]
    public void A_session_s_own_options_win_over_its_letters_and_a_deploy_hand_over_gets_none()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        Said(manager, "s1", Repo, "ask", "A: one\nB: two\n--options\nGo with A\nGo with B");
        Assert.Equal(["Go with A", "Go with B"], Titled("Tasks board").QuestionOptions);

        Said(manager, "s1", Repo, "ask", "Redeploy the portal.\nA: the API\nB: the site", "--deploy");
        Assert.Empty(Titled("Tasks board").QuestionOptions);
    }

    [Fact]
    public void An_ask_with_a_bad_option_is_refused_with_the_limit_and_stores_nothing()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        var refused = Said(manager, "s1", Repo, "ask", "Merge?\n--options\na\nb\nc\nd\ne");

        Assert.Equal(ControlReply.Failed, refused.ExitCode);
        Assert.Contains("at most 4 options", refused.Output);
        Assert.Contains("40 characters", refused.Output);
        var task = Titled("Tasks board");
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.Question.HasNoValue);
        Assert.Empty(task.QuestionOptions);
        Assert.Empty(task.Comments);
    }

    [Fact]
    public void An_ask_with_a_marker_and_no_options_is_refused_too()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");

        Assert.Equal(ControlReply.Failed, Said(manager, "s1", Repo, "ask", "Merge?\n--options").ExitCode);

        Assert.True(Titled("Tasks board").Question.HasNoValue);
    }

    [Fact]
    public void An_ask_without_a_marker_is_as_it_was_and_answered_clears_the_options()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        Said(manager, "s1", Repo, "new", "Tasks board");
        Said(manager, "s1", Repo, "ask", "Merge?\n--options\nMerge it\nNot yet");
        Assert.Equal(2, Titled("Tasks board").QuestionOptions.Count);

        Said(manager, "s1", Repo, "answered");
        Said(manager, "s1", Repo, "ask", "Delete the branch?");

        var task = Titled("Tasks board");
        Assert.Equal("Delete the branch?", task.Question.Value);
        Assert.Empty(task.QuestionOptions);
    }

    // --- copies of resumed sessions (B of the limit-resume fix, 2026-11-28) ------------------------------------------

    // B2: `claude --bg --resume` brought the conversation up as a fork under a new id. Its first prompt is the keeper's
    // limit resume, which names the task: the copy joins that task before its turn, is briefed as its session, and no
    // second task is made.
    [Fact]
    public void A_fork_whose_first_prompt_is_the_limit_resume_joins_the_task_it_names()
    {
        var manager = Started();
        var original = tasks.Create("Limit resume stampede", Maybe<Guid>.None, tasks.NewSession("old", Repo)).Value;
        tasks.SessionEnded("old");

        Hooked(manager, "SessionStart", session: "fork1", source: "fork");
        var line = Hooked(manager, "UserPromptSubmit", session: "fork1", extra: PromptField(SessionKeeper.Continue(original.Id, afterLimit: true)));

        Assert.Single(tasks.Board.Tasks);
        var task = tasks.Board.Tasks.Single();
        Assert.Contains(task.Sessions, s => s.Id == "fork1" && s.IsLive);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Contains("your task is " + original.Id.ToString()[..8], line);
    }

    // The stalled ask names the task by its short form; that joins as well. The user's own words never do.
    [Fact]
    public void A_copy_joins_the_task_a_deskbar_message_names_by_its_short_id_and_never_by_the_users_words()
    {
        var manager = Started();
        var original = tasks.Create("Stalled one", Maybe<Guid>.None, tasks.NewSession("old", Repo)).Value;
        tasks.SessionEnded("old");

        Hooked(manager, "UserPromptSubmit", session: "typed", extra: PromptField("look at task " + original.Id + " please"));
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Sessions, s => s.Id == "typed");

        Hooked(manager, "UserPromptSubmit", session: "fork2", extra: PromptField(SessionBriefing.StalledNudge(original)));
        Assert.Contains(tasks.Board.Tasks.Single().Sessions, s => s.Id == "fork2" && s.IsLive);
    }

    // B3: a fork with no task is told it continues an earlier session and not to create a task.
    [Fact]
    public void A_fork_with_no_task_is_told_not_to_create_one()
    {
        var briefing = Hooked(Started(), "SessionStart", session: "copy1", source: "fork");

        Assert.Contains("This session continues an earlier one and has no task yet. Do not create a task", briefing);
        Assert.Contains("task join <id> --session copy1", briefing);
        Assert.DoesNotContain("Or create one", briefing);
    }

    // Review of the fix: a plain resume of a conversation that never had a task (the user's own `claude --resume`) gets
    // the usual choice, creating a task included.
    [Fact]
    public void A_plain_resume_with_no_task_gets_the_usual_briefing()
    {
        var briefing = Hooked(Started(), "SessionStart", session: "mine", source: "resume");

        Assert.Contains("create its task", briefing);
        Assert.DoesNotContain("continues an earlier one", briefing);
    }

    // Review of the fix: a session whose task is Done may go on to new work with a task of its own.
    [Fact]
    public void Task_new_is_allowed_for_a_session_whose_task_is_done()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "new", "First work").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "done").ExitCode);

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "new", "Next work").ExitCode);
        Assert.Contains(tasks.Board.Tasks, t => t.Title == "Next work");
    }

    // Review of the fix: a comment quoting another task's resume message names the comment's own task, not the quoted one,
    // so a copy whose first prompt is that comment joins the commented task.
    [Fact]
    public void A_quoted_resume_message_does_not_move_a_copy_to_the_quoted_task()
    {
        var manager = Started();
        var commented = tasks.Create("Commented", Maybe<Guid>.None, tasks.NewSession("old1", Repo)).Value;
        var quoted = tasks.Create("Quoted", Maybe<Guid>.None, tasks.NewSession("old2", Repo)).Value;
        tasks.SessionEnded("old1");
        tasks.SessionEnded("old2");

        var comment = SessionBriefing.Commented(commented, "why did this say:\n" + SessionKeeper.Continue(quoted.Id, afterLimit: true));
        Hooked(manager, "UserPromptSubmit", session: "fork3", extra: PromptField(comment));

        Assert.Contains(tasks.Board.Tasks.Single(t => t.Id == commented.Id).Sessions, s => s.Id == "fork3");
        Assert.DoesNotContain(tasks.Board.Tasks.Single(t => t.Id == quoted.Id).Sessions, s => s.Id == "fork3");
    }

    [Fact]
    public void A_fresh_session_is_still_offered_to_create_its_task()
    {
        var briefing = Hooked(Started(), "SessionStart", session: "fresh", source: "startup");

        Assert.Contains("create its task", briefing);
        Assert.DoesNotContain("continues an earlier one", briefing);
    }

    // B4: a title that is one of Deskbar's own prompts is refused, pointing at the task it names.
    [Fact]
    public void Task_new_refuses_a_title_that_is_deskbars_own_prompt()
    {
        var manager = Started();
        var original = tasks.Create("The real work", Maybe<Guid>.None, tasks.NewSession("old", Repo)).Value;
        var before = tasks.Board;

        var resumeTitle = Said(manager, "copy", Repo, "new", SessionKeeper.Continue(original.Id, afterLimit: false));
        var bareTitle = Said(manager, "copy", Repo, "new", "Continue from where you left off. Note: this session was resumed by Deskbar after it stopped.");

        Assert.Equal(ControlReply.Failed, resumeTitle.ExitCode);
        Assert.Contains($"task join {original.Id} --session copy", resumeTitle.Output);
        Assert.Equal(ControlReply.Failed, bareTitle.ExitCode);
        Assert.Contains("join the task you continue", bareTitle.Output);
        Assert.Same(before, tasks.Board);
    }

    // B4: a session already live on an open task is refused a second one, and pointed at a note or a subtask.
    [Fact]
    public void Task_new_refuses_a_session_that_already_has_an_open_task()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", Repo, "new", "First work").ExitCode);
        var before = tasks.Board;

        var reply = Said(manager, "s1", Repo, "new", "Same work again");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("task later", reply.Output);
        Assert.Contains("task subtask", reply.Output);
        Assert.Same(before, tasks.Board);
    }

    // B4: an adopted stranger named after Deskbar's resume message gets its folder's name instead.
    [Fact]
    public void An_adopted_session_named_after_deskbars_prompt_takes_its_folders_name()
    {
        var agent = new ClaudeAgent("stranger", "strange0", Repo, true, false, "Continue from where you left off. Note: this session was resumed by De…");

        Assert.Equal("TaskSpaces", tasks.Adopt(agent, Maybe<Guid>.None).Value.Title);
    }

    // --- the sort-out session's briefing (sort-out session design, steps 4 and 6) -------------------------------------

    const string SortOutFolder = @"C:\Users\me\AppData\Roaming\Deskbar\sort-out";

    [Fact]
    public void A_sort_out_task_gets_the_sort_out_briefing()
    {
        var manager = Started();
        var task = tasks.AddSortOut("Fix the tray icon").Value;
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", SortOutFolder, "join", task.Id.ToString()).ExitCode);

        var briefing = Hooked(manager, "SessionStart", source: "resume", from: SortOutFolder);

        Assert.Contains("task hand-off", briefing);
        Assert.Contains("never edit", briefing);
        Assert.DoesNotContain("Keep working on it", briefing);
    }

    // Final review, I1: the folder is the sort-out session's identity. A session from the sort-out folder on a free task
    // whose flag is down (cleared by a reboot's two missed polls, say) still reads the sort-out briefing when it comes back.
    [Fact]
    public void A_session_from_the_sort_out_folder_on_a_free_task_gets_the_sort_out_briefing_with_the_flag_down()
    {
        var manager = Started();
        var task = tasks.AddNote("Fix the tray icon", Maybe<Guid>.None).Value;
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", SortOutFolder, "join", task.Id.ToString()).ExitCode);
        Assert.False(tasks.Board.Tasks.Single(t => t.Id == task.Id).SortingOut);
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            SortOutFolder = SortOutFolder,
        };

        var reply = new RemoteControl(manager, tasks: tasks, longPath: LongPath, taskSessions: commands)
            .Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", SortOutFolder, "--json", HookOf("SessionStart", "s1", "resume")]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("task hand-off", reply.Output);
        Assert.DoesNotContain("Keep working on it", reply.Output);
    }

    [Fact]
    public void An_ordinary_task_keeps_the_start_briefing()
    {
        var manager = Started();
        tasks.Create("Card work", Maybe<Guid>.None, tasks.NewSession("s1", Repo));

        var briefing = Hooked(manager, "SessionStart", source: "startup");

        Assert.Contains("Your task is", briefing);
        Assert.DoesNotContain("task hand-off", briefing);
    }

    // A fresh sort-out session has no task at its SessionStart: Deskbar joins it only once `claude --bg` has answered and
    // the list shows it, and the session joins itself on its first message. That first message (ClaudeStart.FirstMessage)
    // names the task, so its UserPromptSubmit is where the session learns it sorts the task out rather than works on it.
    [Fact]
    public void A_start_prompt_naming_a_sort_out_task_gets_the_sort_out_briefing()
    {
        var manager = Started();
        var task = tasks.AddSortOut("Fix the tray icon").Value;

        var reply = HookedAs(manager, "UserPromptSubmit", session: BackgroundId, background: true, prompt: ClaudeStart.FirstMessage(task));

        Assert.Contains("task hand-off", reply);
        Assert.Contains($"--session {BackgroundId}", reply);
    }

    [Fact]
    public void A_start_prompt_naming_an_ordinary_task_gets_no_sort_out_briefing()
    {
        var manager = Started();
        var task = tasks.AddNote("Fix the strip", IdOf(manager, "Deskbar")).Value;

        var reply = HookedAs(manager, "UserPromptSubmit", session: BackgroundId, background: true, prompt: ClaudeStart.FirstMessage(task));

        Assert.DoesNotContain("task hand-off", reply);
    }
}
