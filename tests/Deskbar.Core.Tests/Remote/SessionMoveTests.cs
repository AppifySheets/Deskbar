using System.Text;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// Restart on another machine (server-first placement PR 3b, SessionMove): where `--on` points, why a folder may not move,
// the resume's words and arguments, the chunks, the server's staging and placing, and the new messages on the wire.
public sealed class SessionMoveTests : IDisposable
{
    const string Session = "0a1b2c3d-1111-2222-3333-444455556666";
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-move-test-" + Guid.NewGuid().ToString("N"));
    readonly Guid task = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
    }

    // A paired server as a move sees it: connected and taking moved sessions unless told otherwise.
    static ServerLink Server(string machine, LinkState state = LinkState.Connected, bool moves = true) =>
        new(Guid.NewGuid(), machine, new LinkStatus(state, "100.64.0.1:47821", state == LinkState.Connected ? machine : null)
        {
            PeerFeatures = state == LinkState.Connected
                ? moves ? [LinkFeatures.HostedStart, LinkFeatures.SessionMove] : [LinkFeatures.HostedStart]
                : [],
        });

    // Git as a move reads it: per folder, whether it is dirty and how many commits no branch on origin has (none: git failed).
    sealed class FakeGit(Dictionary<string, (bool Dirty, string Count)> folders) : IGit
    {
        public List<string> Asked { get; } = [];

        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments)
        {
            Asked.Add(repoOrWorktree);
            var (dirty, count) = folders[repoOrWorktree];
            // Only the id count answers; the patch check after it (SessionMove.NotLanded) finds no default branch here, so
            // the count stands as given. A checkout's top folder is the folder itself (SessionMove.Held).
            return Task.FromResult(arguments is ["rev-parse", "--show-toplevel"]
                ? Result.Success(repoOrWorktree + "\n")
                : arguments is ["rev-parse", "--is-inside-work-tree"]
                ? Result.Success("true\n")
                : arguments[0] == "status"
                ? Result.Success(dirty ? " M a.cs\n" : "")
                : arguments is not ["rev-list", "--count", ..] ? Result.Failure<string>("fatal: not in this fake")
                : count.Length > 0 ? Result.Success(count + "\n") : Result.Failure<string>("fatal: bad revision 'HEAD'"));
        }

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    static string Line(string cwd) => JsonSerializer.Serialize(new { type = "user", cwd });

    // ---- where --on points ----

    [Fact]
    public void Here_is_this_pc_for_a_session_on_a_server_and_refused_for_one_here()
    {
        var server = Server("IT-PC094");

        Assert.Equal(SessionMove.HereTarget, SessionMove.Resolve("HERE", server.Id, [server]).Value);
        Assert.Equal("The session already runs on this PC.", SessionMove.Resolve("here", Maybe<Guid>.None, [server]).Error);
    }

    // Deskbar-reports #140 and #142: a session on a server told to move to the PC keeping the task list typed that PC's
    // name, and was refused with "No paired server is called ...". The name means this PC, as "here" does, and wins over
    // a server of the same name, as a pin's does. Without a name (ThisPc.Unknown) only "here" names this PC.
    [Fact]
    public void This_pcs_own_machine_name_means_here()
    {
        var server = Server("IT-PC094");
        var me = new ThisPc("DESKTOP-EUMPUNP", []);

        Assert.Equal(SessionMove.HereTarget, SessionMove.Resolve("desktop-eumpunp", server.Id, [server], me).Value);
        Assert.Equal("The session already runs on this PC.", SessionMove.Resolve("DESKTOP-EUMPUNP", Maybe<Guid>.None, [server], me).Error);
        Assert.Equal(SessionMove.HereTarget, SessionMove.Resolve("IT-PC094", server.Id, [server], new ThisPc("IT-PC094", [])).Value);
        Assert.StartsWith("No paired server is called DESKTOP-EUMPUNP", SessionMove.Resolve("DESKTOP-EUMPUNP", server.Id, [server]).Error);
    }

    [Fact]
    public void A_server_is_found_by_its_machine_name_in_any_case_or_its_id()
    {
        var server = Server("IT-PC094");

        var byName = SessionMove.Resolve("it-pc094", Maybe<Guid>.None, [server]).Value;
        Assert.Equal(server.Id, byName.Server.Value);
        Assert.Equal("IT-PC094", byName.Word);
        Assert.False(byName.Here);
        Assert.Equal(server.Id, SessionMove.Resolve(server.Id.ToString(), Maybe<Guid>.None, [server]).Value.Server.Value);
    }

    [Fact]
    public void Each_refusal_says_why_before_anything_stops()
    {
        var on = Server("IT-PC094");
        var down = Server("IT-PC095", LinkState.Connecting);
        var older = Server("IT-PC096", moves: false);
        IReadOnlyList<ServerLink> all = [on, down, older];

        Assert.Equal("The session already runs on IT-PC094.", SessionMove.Resolve("IT-PC094", on.Id, all).Error);
        Assert.Equal("IT-PC095 is not connected, so the session cannot move there now.", SessionMove.Resolve("IT-PC095", Maybe<Guid>.None, all).Error);
        Assert.Contains("cannot take a moved session yet", SessionMove.Resolve("IT-PC096", Maybe<Guid>.None, all).Error);
        Assert.Equal("No paired server is called NOPE. This PC is paired with IT-PC094, IT-PC095, IT-PC096.",
            SessionMove.Resolve("NOPE", Maybe<Guid>.None, all).Error);
        Assert.Contains("paired with no server", SessionMove.Resolve("IT-PC094", Maybe<Guid>.None, []).Error);
        Assert.Contains("Say where", SessionMove.Resolve("  ", Maybe<Guid>.None, all).Error);
    }

    [Fact]
    public void The_menu_lists_servers_that_take_a_move_and_this_pc_only_for_a_hosted_session()
    {
        var a = Server("IT-PC094");
        var b = Server("IT-PC095");
        var older = Server("IT-PC096", moves: false);
        var down = Server("IT-PC097", LinkState.Connecting);
        IReadOnlyList<ServerLink> all = [a, b, older, down];

        Assert.Equal(["IT-PC094", "IT-PC095"], SessionMove.Targets(Maybe<Guid>.None, all).Select(t => t.Label));
        Assert.Equal(["IT-PC095", "This PC"], SessionMove.Targets(a.Id, all).Select(t => t.Label));
        Assert.Equal("here", SessionMove.Targets(a.Id, all)[^1].Word);
    }

    [Fact]
    public void The_session_that_moves_is_the_latest_one_not_replaced()
    {
        var at = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var older = new TaskSession("old", "C:\\r", at, Maybe<DateTimeOffset>.None);
        var copy = new TaskSession("copy", "C:\\r", at.AddMinutes(2), Maybe<DateTimeOffset>.None) { ReplacedAt = at.AddMinutes(3) };
        var latest = new TaskSession("latest", "C:\\r", at.AddMinutes(1), at.AddMinutes(4));
        var item = new TaskItem(Guid.NewGuid(), "t", Maybe<Guid>.None, Deskbar.Core.Tasks.TaskStatus.InProgress, "", Maybe<string>.None,
            at, at, at, [older, copy, latest], []);

        Assert.Equal("latest", SessionMove.SessionOf(item).Value.Id);
        Assert.True(SessionMove.SessionOf(item with { Sessions = [] }).HasNoValue);
    }

    // ---- the work must be pushed ----

    // Review of PR 3b, finding 1: the commits no branch on origin has, not the upstream, so a detached worktree (a server's)
    // with nothing of its own moves, and git's failure keeps the session where it is.
    [Fact]
    public void A_folder_moves_only_when_everything_is_on_origin()
    {
        Assert.True(SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(false, 0)).HasNoValue);
        Assert.Contains("uncommitted changes", SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(true, 0)).Value);
        Assert.Contains("could not tell whether C:\\r holds work origin lacks (fatal: bad object)",
            SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(false, Maybe<int>.None) { Problem = "fatal: bad object" }).Value);
        Assert.True(SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(false, 0) { NotARepo = true }).HasNoValue);
        Assert.Contains("1 commit that no branch on origin has", SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(false, 1)).Value);
        Assert.Contains("3 commits that no branch", SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(false, 3)).Value);
    }

    // Deskbar task deeb36dd: the refusal names the changed files, and Claude Code's per-machine settings file (which Deskbar
    // writes itself when the MCP question is answered from the task) is not work that holds a session back.
    [Fact]
    public void The_changed_files_are_named_and_the_per_machine_settings_do_not_count()
    {
        var porcelain = " M src/a.cs\nM  .claude/settings.local.json\nR  old.txt -> docs/new.txt\n M \"with space.md\"\n";
        Assert.Equal(["src/a.cs", "docs/new.txt", "with space.md"], SessionMove.ChangedFiles(porcelain));
        Assert.Empty(SessionMove.ChangedFiles(" M .claude/settings.local.json"));
        Assert.Empty(SessionMove.ChangedFiles(""));
        Assert.Contains("uncommitted changes (src/a.cs, b.cs).",
            SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(true, 0) { Changed = ["src/a.cs", "b.cs"] }).Value);
        Assert.Contains("(1, 2, 3, 4, 5 and 2 more)",
            SessionMove.NotPushed("C:\\r", new SessionMove.WorkFacts(true, 0) { Changed = ["1", "2", "3", "4", "5", "6", "7"] }).Value);
    }

    // The folders a move checks: the one it joined from, the transcript's last cwd, and each worktree it worked in.
    [Fact]
    public void The_work_folders_are_the_joined_one_the_last_cwd_and_the_worktrees_worked_in()
    {
        var lines = new[]
        {
            Line(@"E:\repos\app"),
            Line(@"E:\repos\app\.claude\worktrees\feat-a\src"),
            "not json",
            Line(@"E:\repos\app\.claude\worktrees\feat-b"),
        };

        Assert.Equal(@"E:\repos\app\.claude\worktrees\feat-b", SessionMove.LastCwd(lines).Value);
        var folders = SessionMove.WorkFolders(@"E:\repos\app\", lines);
        Assert.Equal(@"E:\repos\app", folders[0]);
        Assert.Contains(@"E:\repos\app\.claude\worktrees\feat-b", folders);
        Assert.Equal(folders.Count, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(SessionMove.LastCwd(["x"]).HasNoValue);
    }

    // A worktree it entered with commits nobody pushed refuses the move even when the folder it joined from is clean; a
    // folder that is gone is passed over.
    [Fact]
    public async Task A_worktree_the_session_entered_with_unpushed_commits_refuses_the_move()
    {
        var git = new FakeGit(new()
        {
            [@"E:\repos\app"] = (false, "0"),
            [@"E:\repos\app\.claude\worktrees\feat"] = (false, "2"),
        });
        var folders = new[] { @"E:\repos\app", @"E:\gone", @"E:\repos\app\.claude\worktrees\feat" };

        var why = await SessionMove.Unpushed(git, folders, folder => folder != @"E:\gone");

        Assert.Contains("2 commits that no branch on origin has", why.Value);
        Assert.DoesNotContain(@"E:\gone", git.Asked);
        Assert.True((await SessionMove.Unpushed(git, folders.Take(1), _ => true)).HasNoValue);
    }

    // StartOn takes the server's name only while the name can mean nothing else; otherwise its id, which placement reads.
    [Fact]
    public void The_pin_is_the_machine_name_unless_it_could_mean_another_server_or_a_keyword()
    {
        var a = Server("IT-PC094");
        var labelled = Server("VPS-1") with { Host = new HostInfo(HostOs.Windows, "VPS-1", "2.6", ["it-pc094"]) };
        var keyword = Server("server");

        Assert.Equal("IT-PC094", SessionMove.PinFor(a, [a]));
        Assert.Equal(a.Id.ToString(), SessionMove.PinFor(a, [a, labelled]));
        Assert.Equal(keyword.Id.ToString(), SessionMove.PinFor(keyword, [keyword]));
        var wanted = SessionPlacement.WantedFor(Maybe.From(a.Id.ToString()), "", [a, labelled]);
        Assert.Equal(WantedKind.Named, wanted.Kind);
        Assert.True(SessionPlacement.Matches(a, a.Id.ToString()));
        Assert.False(SessionPlacement.Matches(labelled, a.Id.ToString()));
    }

    // ---- the resume ----

    [Fact]
    public void The_resume_names_both_machines_and_ends_on_the_tasks_line()
    {
        var message = SessionMove.ResumeMessage(task, "IT-PC094", "this PC");

        Assert.Contains("from IT-PC094 to this PC", message);
        Assert.EndsWith(SessionKeeper.TaskLine(task), message);
        Assert.DoesNotContain("make a worktree of your own", message);
    }

    // Deskbar-reports #140: words that waited unread on the machine the session left come in its resume, before the task's
    // line, which stays last for the prompt hook. Nothing unread leaves the message as it was.
    [Fact]
    public void Unread_words_from_the_server_go_into_the_resume_before_the_tasks_line()
    {
        var message = SessionMove.ResumeMessage(task, "IT-PC094", "this PC");

        var with = SessionMove.ResumeWithUnread(message, task, "IT-PC094", "Deskbar: the user commented on your task:\n\nand build it\n");

        Assert.StartsWith("Deskbar moved this session from IT-PC094 to this PC", with);
        Assert.Contains("reached you on IT-PC094 before the move", with);
        Assert.Contains("and build it", with);
        Assert.EndsWith(SessionKeeper.TaskLine(task), with);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(with, SessionKeeper.TaskLine(task)));
        Assert.Equal(message, SessionMove.ResumeWithUnread(message, task, "IT-PC094", Maybe<string>.None));
        Assert.Equal(message, SessionMove.ResumeWithUnread(message, task, "IT-PC094", "  \n"));
    }

    // A huge inbox is cut, so the leave's answer stays far under the link's frame (review of the fix, finding 3).
    [Fact]
    public void Unread_words_are_cut_at_the_limit_and_say_so()
    {
        Assert.Equal("short", SessionMove.CutUnread("short"));
        var cut = SessionMove.CutUnread(new string('x', SessionMove.UnreadLimit + 10));
        Assert.StartsWith(new string('x', SessionMove.UnreadLimit), cut);
        Assert.Contains("still in the session's inbox", cut);
    }

    // Task 12bb31f2, review of PR 1209 finding 3: a session that began fresh resumes in a main checkout (or a fresh worktree)
    // and is told to start from origin's default branch in a worktree of its own.
    [Fact]
    public void A_fresh_session_is_told_to_start_from_the_default_branch()
    {
        var message = SessionMove.ResumeMessage(task, "IT-PC094", "this PC", "main");

        Assert.Contains("make a worktree of your own from origin/main", message);
        Assert.EndsWith(SessionKeeper.TaskLine(task), message);
    }

    [Fact]
    public void The_resume_on_a_server_is_a_background_resume_with_a_task_sessions_options()
    {
        var arguments = SessionMove.ResumeArguments(Session, "moved", "opus");

        Assert.Equal("--bg", arguments[0]);
        Assert.Equal(["--resume", Session, "moved"], arguments.TakeLast(3));
        Assert.Contains(ClaudeStart.BypassInCycle, arguments);
        Assert.Equal("opus", arguments[arguments.ToList().IndexOf("--model") + 1]);
    }

    [Fact]
    public void A_transcript_goes_in_chunks_of_at_most_the_budget()
    {
        Assert.Equal([(0L, 0)], SessionMove.Chunks(0));
        Assert.Equal([(0L, 10)], SessionMove.Chunks(10, budget: 10));
        Assert.Equal([(0L, 10), (10L, 10), (20L, 5)], SessionMove.Chunks(25, budget: 10));
    }

    // ---- the server stages and places ----

    TranscriptPut Put(string text, long offset, bool last = false, string session = Session) =>
        new(Guid.NewGuid(), task, session, offset, TranscriptMirror.Encode(Encoding.UTF8.GetBytes(text)), last);

    [Fact]
    public void Chunks_are_staged_in_order_and_a_gap_is_refused()
    {
        Assert.Equal(6, SessionMove.Stage(temp, Put("{a}\n{b", 0)).Value);
        Assert.Equal(8, SessionMove.Stage(temp, Put("}\n", 6, last: true)).Value);
        Assert.Contains("does not follow", SessionMove.Stage(temp, Put("x", 99)).Error);
        Assert.Equal("{a}\n{b}\n", File.ReadAllText(SessionMove.StagedPath(temp, Session)));
        // Offset 0 starts the staged file over, as a move begun again does.
        Assert.Equal(2, SessionMove.Stage(temp, Put("{}", 0)).Value);
        Assert.Equal("{}", File.ReadAllText(SessionMove.StagedPath(temp, Session)));
    }

    [Fact]
    public void A_session_id_that_is_not_a_plain_name_is_refused() =>
        Assert.Contains("refused", SessionMove.Stage(temp, Put("x", 0, session: "..\\..\\evil")).Error);

    [Fact]
    public void The_staged_transcript_replaces_the_one_where_claude_reads_it()
    {
        SessionMove.Stage(temp, Put("{new}\n", 0, last: true));
        var target = Path.Combine(temp, "projects", "C--work", Session + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "{old}\n");

        Assert.True(SessionMove.Place(SessionMove.StagedPath(temp, Session), target).IsSuccess);
        Assert.Equal("{new}\n", File.ReadAllText(target));
        Assert.False(File.Exists(SessionMove.StagedPath(temp, Session)));
        // A repeated start finds the transcript already in place.
        Assert.True(SessionMove.Place(SessionMove.StagedPath(temp, Session), target).IsSuccess);
    }

    [Fact]
    public void Nothing_staged_and_nothing_there_is_nothing_to_resume() =>
        Assert.Contains("did not arrive", SessionMove.Place(SessionMove.StagedPath(temp, Session), Path.Combine(temp, "none.jsonl")).Error);

    // ---- the pipe and the board ----

    // A board in memory, as the other pipe tests keep theirs.
    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // `task restart <id> --on <where>`, the menus' "Restart on" twin: the word goes to the app as typed, the reply carries the
    // app's sentence as `outcome`, a refusal comes back as the reply's failure, and a missing --on says how to write it.
    [Fact]
    public void Task_restart_hands_the_word_to_the_app_and_answers_with_its_outcome()
    {
        var clock = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var tasks = new TaskService(new MemoryTaskStore(), () => clock);
        var item = tasks.AddNote("migrate", Maybe<Guid>.None).Value;
        var asked = new List<string>();
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            RestartOn = (_, where) =>
            {
                asked.Add(where);
                return where == "IT-PC094" ? "Restarting the session on IT-PC094." : Result.Failure<string>("No paired server is called x.");
            },
        };
        var control = new RemoteControl(new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore()),
            tasks: tasks, taskSessions: commands);

        var went = control.Execute(["task", "restart", item.Id.ToString(), "--on", "IT-PC094"]);
        Assert.Equal(ControlReply.Ok, went.ExitCode);
        Assert.Equal("Restarting the session on IT-PC094.", JsonDocument.Parse(went.Output).RootElement.GetProperty("outcome").GetString());
        var refused = control.Execute(["task", "restart", item.Id.ToString(), "--on", "x"]);
        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("No paired server is called x.", refused.Output);
        Assert.Contains("--on <machine|here>", control.Execute(["task", "restart", item.Id.ToString()]).Output);
        Assert.Equal(["IT-PC094", "x"], asked);
    }

    // A session moved back to this PC loses its server on every entry, so its next rejoin here is this PC's own (a rejoin
    // keeps the host the entry had).
    [Fact]
    public void A_session_moved_here_is_this_pcs_from_its_next_join_on()
    {
        var clock = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var tasks = new TaskService(new MemoryTaskStore(), () => clock);
        var item = tasks.AddNote("migrate", Maybe<Guid>.None).Value;
        var server = Guid.NewGuid();
        Assert.True(tasks.Join(item.Id, tasks.NewSession(Session, "C:\\r") with { Host = server }).IsSuccess);
        tasks.RunsOn(Session, server);

        Assert.True(tasks.MovedHere(item.Id, Session).IsSuccess);
        Assert.True(tasks.HostOf(Session).HasNoValue);
        Assert.True(tasks.Join(item.Id, tasks.NewSession(Session, "C:\\r")).IsSuccess);
        Assert.False(tasks.Board.Tasks.Single(t => t.Id == item.Id).Sessions.Single().Hosted);
    }

    // ---- the wire ----

    [Fact]
    public void The_new_messages_survive_a_round_trip()
    {
        LinkMessage[] all =
        [
            new TranscriptPut(Guid.NewGuid(), task, Session, 384, "e30K", true),
            new TranscriptPutDone(Guid.NewGuid(), 387, null),
            new TranscriptPutDone(Guid.NewGuid(), 0, "a chunk at 99 does not follow the 0 bytes staged"),
            new RunCommand(Guid.NewGuid(), task, Session, nameof(CommandShell.PowerShell), "dotnet ef database update"),
            new RunOutput(Guid.NewGuid(), 3, "done\n", 0, null),
            new RunOutput(Guid.NewGuid(), 0, "", 1, "the server has no record of this session"),
            new RunStop(Guid.NewGuid()),
        ];
        all.ToList().ForEach(m => Assert.Equal(m, LinkJson.Read(LinkJson.Write(m)).Value));
    }

    [Fact]
    public void A_start_carries_its_resume_and_an_older_clients_start_reads_as_a_fresh_one()
    {
        var resumed = new StartHosted(task, "t", new HostedFolder("owner/repo", "https://github.com/owner/repo.git", "feature"),
            ["--bg", "--resume", Session, "moved"], "", "") { Resume = Session };
        var read = (StartHosted)LinkJson.Read(LinkJson.Write(resumed)).Value;

        Assert.Equal(Session, read.Resume);
        Assert.Equal(resumed.Arguments, read.Arguments);
        var older = (StartHosted)LinkJson.Read(LinkJson.Write(resumed with { Resume = null })).Value;
        Assert.Null(older.Resume);
    }

    [Fact]
    public void A_restart_waiting_for_its_server_survives_a_save()
    {
        var target = Guid.NewGuid();
        var saved = new HostedStartsSaved([], [])
        {
            Moves = [new SavedHostedMove(task, "C:\\r", Session, "t", "owner/repo", "https://github.com/owner/repo.git", "feature", ["--bg", "--resume", Session]) { Target = target }],
        };
        var path = Path.Combine(temp, HostedStartsSaved.FileName);

        Assert.True(saved.Write(path).IsSuccess);
        var read = HostedStartsSaved.Read(path);
        Assert.Equal(Session, Assert.Single(read.Moves).Resume);
        Assert.Equal(saved.Moves[0].Arguments, read.Moves[0].Arguments);
        Assert.Equal(target, read.Moves[0].Target);
    }

    // Deskbar-reports #104: only the server's own refusal to leave work behind is overridden toward this PC, and the line
    // that says so keeps what is there without the advice to commit first.
    [Fact]
    public void A_work_refusal_is_told_apart_from_a_link_failure_and_keeps_its_first_sentence()
    {
        var refusal = SessionMove.NotPushed(@"D:\users\x\remote-work\stock\.claude\worktrees\remote-main-67e606e2",
            new SessionMove.WorkFacts(true, 0)).Value;

        Assert.True(SessionMove.IsWorkRefusal(refusal));
        Assert.False(SessionMove.IsWorkRefusal("no answer within 90 seconds"));
        Assert.False(SessionMove.IsWorkRefusal("the other PC is not connected"));
        Assert.Equal(@"D:\users\x\remote-work\stock\.claude\worktrees\remote-main-67e606e2 has uncommitted changes", SessionMove.WhatStayed(refusal));
    }

    // ---- a move carries its work (Deskbar task 203b7362) ----

    static SessionMove.WorkFacts Held(int commits) => new(true, commits);

    [Fact]
    public void Work_in_the_folder_the_session_resumes_from_is_carried_and_work_elsewhere_refuses()
    {
        var worktree = @"D:\repos\x\.claude\worktrees\topic";
        var mine = (worktree, "has uncommitted changes", Held(0));
        var main = (@"D:\repos\x", @"D:\repos\x has uncommitted changes.", Held(0));

        Assert.True(SessionMove.CarryFolder([], worktree).Value.HasNoValue);
        Assert.Equal(worktree, SessionMove.CarryFolder([mine], worktree + "\\").Value.Value);
        Assert.Contains("not the folder the session resumes from", SessionMove.CarryFolder([main], worktree).Error);
        Assert.Contains("one folder, and 2 hold some", SessionMove.CarryFolder([mine, main], worktree).Error);
        // A folder git could not read says nothing of what it holds: still refused.
        var unread = (worktree, "git could not tell whether ...", new SessionMove.WorkFacts(false, Maybe<int>.None));
        Assert.True(SessionMove.CarryFolder([unread], worktree).IsFailure);
    }

    // Deskbar task 4f327f4a: the one folder holding work is sent, even when the transcript last stood in the main checkout.
    [Fact]
    public void The_one_folder_holding_work_is_the_folder_sent()
    {
        var joined = @"E:\repos\x";
        var worktree = @"E:\repos\x\.claude\worktrees\topic";
        var other = @"E:\repos\x\.claude\worktrees\other";
        var mine = (worktree, "has uncommitted changes", Held(0));
        var main = (joined, "has uncommitted changes", Held(0));

        // Work in the worktree, last cwd in the main checkout: the worktree goes, and its work can be carried.
        Assert.Equal(worktree, SessionMove.SendFolder([mine], Maybe<string>.None, joined));
        Assert.Equal(worktree, SessionMove.CarryFolder([mine], SessionMove.SendFolder([mine], Maybe<string>.None, joined)).Value.Value);
        // Work in the worktree, last cwd in another worktree: still the one with the work.
        Assert.Equal(worktree, SessionMove.SendFolder([mine], other, joined));
        // Nothing held: the last worktree, else the joined folder, as before.
        Assert.Equal(other, SessionMove.SendFolder([], other, joined));
        Assert.Equal(joined, SessionMove.SendFolder([], Maybe<string>.None, joined));
        // Several held: as before, and CarryFolder refuses them.
        Assert.Equal(other, SessionMove.SendFolder([mine, main], other, joined));
        // Stray work in the main checkout never beats the worktree the session last worked in: refused as before.
        Assert.Equal(other, SessionMove.SendFolder([main], other, joined));
        Assert.Contains("not the folder the session resumes from", SessionMove.CarryFolder([main], SessionMove.SendFolder([main], other, joined)).Error);
        // With no last worktree, the main checkout's work is the session's own (it worked there): sent, as before.
        Assert.Equal(joined, SessionMove.SendFolder([main], Maybe<string>.None, joined));
    }

    // Deskbar-reports #170: a session that resumes from a clean, pushed worktree is not refused over changes in its repo's
    // main checkout. They are set aside (they stay, untouched), while work in the worktree is still carried and work in
    // any other folder still refuses.
    [Fact]
    public void The_main_checkout_of_the_last_worktree_does_not_refuse_the_move()
    {
        var joined = @"E:\repos\x";
        var worktree = @"E:\repos\x\.claude\worktrees\topic";
        var main = (@"E:\repos\X\", "has uncommitted changes", Held(0));
        var mine = (worktree, "has uncommitted changes", Held(1));
        var elsewhere = (@"E:\repos\y", "has uncommitted changes", Held(0));

        // The report's case: only the main checkout holds changes, the session last stood in its worktree.
        var (moving, stays) = SessionMove.MovingHeld([main], worktree);
        Assert.Empty(moving);
        Assert.Single(stays);
        Assert.Equal(worktree, SessionMove.SendFolder(moving, worktree, joined));
        Assert.True(SessionMove.CarryFolder(moving, worktree).Value.HasNoValue);

        // Work in the worktree beside it: the worktree's work is carried, alone.
        (moving, _) = SessionMove.MovingHeld([main, mine], worktree);
        Assert.Equal(worktree, SessionMove.CarryFolder(moving, SessionMove.SendFolder(moving, worktree, joined)).Value.Value);

        // Work in another repo still refuses; with no last worktree the main checkout is the session's own, kept.
        (moving, _) = SessionMove.MovingHeld([main, elsewhere], worktree);
        Assert.Contains("not the folder the session resumes from", SessionMove.CarryFolder(moving, worktree).Error);
        Assert.Single(SessionMove.MovingHeld([main], Maybe<string>.None).Moving);
        // Commits origin lacks in the main checkout may be the session's own: they still refuse (review).
        var committed = (@"E:\repos\x", "has 2 commits origin does not have", Held(2));
        Assert.Single(SessionMove.MovingHeld([committed], worktree).Moving);
        Assert.Equal(Maybe.From(@"E:\repos\x"), WorktreeOwnership.MainCheckoutOf(worktree + @"\src"));
        Assert.True(WorktreeOwnership.MainCheckoutOf(joined).HasNoValue);
    }

    // Git with a top folder per folder asked (SessionMove.LastWorktree, Held), and the work FakeGit reads for each top folder.
    sealed class PlacingGit(Dictionary<string, string> tops, Dictionary<string, (bool Dirty, string Count)> work) : IGit
    {
        readonly FakeGit facts = new(work);

        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) =>
            arguments is ["rev-parse", "--show-toplevel"]
                ? Task.FromResult(tops.TryGetValue(repoOrWorktree, out var top) ? Result.Success(top + "\n") : Result.Failure<string>("fatal: not a git repository"))
                : facts.Run(repoOrWorktree, arguments);

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    // Deskbar task 0e6b8b68: a nested worktree name (worktrees\a\b) is the worktree git places, not the plain folder
    // worktrees\a that WorktreeRoot stops at (git places that in the main checkout, which resumed the session on the
    // default branch). A cwd the session deleted is asked through the nearest folder above it that is still there.
    [Fact]
    public async Task The_last_worktree_is_the_one_git_places_even_with_a_nested_name()
    {
        var main = @"E:\repos\x";
        var nested = @"E:\repos\x\.claude\worktrees\a\b";
        var git = new PlacingGit(new(StringComparer.OrdinalIgnoreCase)
        {
            [nested] = "E:/repos/x/.claude/worktrees/a/b",
            [nested + @"\src"] = "E:/repos/x/.claude/worktrees/a/b",
            [@"E:\repos\x\.claude\worktrees\a"] = "E:/repos/x",
        }, []);
        bool There(string folder) => !string.Equals(folder, nested + @"\src\gone", StringComparison.OrdinalIgnoreCase);

        Assert.Equal(nested, (await SessionMove.LastWorktree(git, [Line(main), Line(nested + @"\src")], There)).Value);
        Assert.Equal(nested, (await SessionMove.LastWorktree(git, [Line("e:/repos/x/.claude/worktrees/a/b/src/gone")], There)).Value);
        // Only a plain folder left where the worktree was: git places it in the main checkout, so there is no last worktree.
        Assert.True((await SessionMove.LastWorktree(git, [Line(@"E:\repos\x\.claude\worktrees\a")], There)).HasNoValue);
        // A last cwd outside every worktree, or a worktree no longer on this PC.
        Assert.True((await SessionMove.LastWorktree(git, [Line(nested), Line(main)], There)).HasNoValue);
        Assert.True((await SessionMove.LastWorktree(git, [Line(@"E:\repos\x\.claude\worktrees\c")], _ => false)).HasNoValue);
    }

    // Deskbar task 0e6b8b68, the hosted start's side of Deskbar-reports #170: an earlier session that joined from a main
    // checkout with uncommitted changes but worked in a clean, pushed worktree left nothing behind. One that worked in the
    // main checkout itself, or left work in its worktree, still did.
    [Fact]
    public async Task An_earlier_session_that_worked_in_a_worktree_does_not_answer_for_the_main_checkouts_changes()
    {
        IReadOnlyList<string> All(string folder, IReadOnlyList<string> changed) => changed;
        IReadOnlyList<string> None(string folder, IReadOnlyList<string> changed) => [];
        var main = @"E:\repos\x";
        var worktree = @"E:\repos\x\.claude\worktrees\topic";
        var tops = new Dictionary<string, string> { [main] = main, [worktree] = worktree };
        var dirtyMain = new PlacingGit(tops, new() { [main] = (true, "0"), [worktree] = (false, "0") });

        // The task's case: joined from the dirty main checkout, last worked in its clean worktree.
        Assert.True((await SessionMove.LeftBehind(dirtyMain, main, [Line(main), Line(worktree)], _ => true, All)).HasNoValue);
        // Its worktree removed since: the transcript still says it last worked there.
        Assert.True((await SessionMove.LeftBehind(dirtyMain, main, [Line(main), Line(worktree)], folder => folder != worktree, All)).HasNoValue);
        // A session that never left the main checkout answers for the changes there it made, and only for those (#176).
        Assert.Contains("uncommitted", (await SessionMove.LeftBehind(dirtyMain, main, [Line(main)], _ => true, All)).Value);
        Assert.True((await SessionMove.LeftBehind(dirtyMain, main, [Line(main)], _ => true, None)).HasNoValue);
        // Commits origin lacks there still refuse, and the reason is the commits, not the changes that are not its own.
        var committed = new PlacingGit(tops, new() { [main] = (true, "2"), [worktree] = (false, "0") });
        Assert.Contains("2 commits", (await SessionMove.LeftBehind(committed, main, [Line(main)], _ => true, None)).Value);
        // Work in the worktree itself still counts, whoever made it.
        var dirtyWorktree = new PlacingGit(tops, new() { [main] = (false, "0"), [worktree] = (true, "0") });
        Assert.True((await SessionMove.LeftBehind(dirtyWorktree, main, [Line(main), Line(worktree)], _ => true, None)).HasValue);
    }

    [Fact]
    public void Work_is_staged_beside_the_transcript_not_over_it()
    {
        var transcript = SessionMove.Stage(temp, new TranscriptPut(Guid.NewGuid(), task, Session, 0, TranscriptMirror.Encode("{}\n"u8), true));
        var work = SessionMove.Stage(temp, new TranscriptPut(Guid.NewGuid(), task, Session, 0, TranscriptMirror.Encode([1, 2, 3, 4, 5]), true) { Work = true });

        Assert.Equal(3, transcript.Value);
        Assert.Equal(5, work.Value);
        Assert.Equal([1, 2, 3, 4, 5], File.ReadAllBytes(SessionMove.StagedWorkPath(temp, Session)));
        Assert.Equal("{}\n", File.ReadAllText(SessionMove.StagedPath(temp, Session)));
    }

    [Fact]
    public void The_carrying_messages_survive_a_round_trip()
    {
        LinkMessage[] all =
        [
            new WorkWant(Guid.NewGuid(), task, Session, 393216),
            new WorkPart(Guid.NewGuid(), 0, "AQID", true, null),
            new WorkPart(Guid.NewGuid(), 0, "", false, "this server packed no work for that session"),
            new TranscriptPut(Guid.NewGuid(), task, Session, 0, "AQID", true) { Work = true },
        ];
        all.ToList().ForEach(m => Assert.Equal(m, LinkJson.Read(LinkJson.Write(m)).Value));
        var start = new StartHosted(task, "t", new HostedFolder(null, "https://github.com/owner/repo.git", "main"), [], "", "") { Resume = Session, CarriesWork = true };
        Assert.True(((StartHosted)LinkJson.Read(LinkJson.Write(start)).Value).CarriesWork);
        var carried = new CarriedWork("abc", "topic", 2, ["a.cs"], ["notes.md"], []);
        var done = (HostedActDone)LinkJson.Read(LinkJson.Write(new HostedActDone(Guid.NewGuid(), "ended", null) { Carried = carried })).Value;
        Assert.Equal("2 commits origin lacks, 1 changed file (a.cs), 1 untracked file (notes.md)", done.Carried!.Summary);
        Assert.Equal("topic", done.Carried.Branch);
    }

    [Fact]
    public void A_session_whose_work_came_is_told_so_and_where_its_branch_is()
    {
        var message = SessionMove.ResumeMessage(task, "IT-PC094", "this PC", default,
            new CarriedWork("0123456789ab", "topic", 1, ["a.cs"], [], ["big.bin"]));

        Assert.Contains("its work came with it: 1 commit origin lacks, 1 changed file (a.cs)", message);
        Assert.Contains("HEAD 01234567, branch topic on IT-PC094", message);
        Assert.Contains("big.bin", message);
        Assert.DoesNotContain("reached it only through origin", message);
    }
}
