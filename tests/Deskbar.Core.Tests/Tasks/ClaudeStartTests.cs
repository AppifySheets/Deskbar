using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// What Deskbar says to a new Claude session and where it starts it (design:
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md). Pure: nothing here starts a process.
[Trait("Category", "WindowsOnly")]
public class ClaudeStartTests
{
    static readonly DateTimeOffset t0 = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid taskId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    static readonly Guid ws = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid otherWs = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // Task e52e33cb: a start always names its model, in front of the first message.
    [Fact]
    public void The_start_arguments_name_the_model_before_the_first_message()
    {
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None);

        Assert.Equal(["--bg", "--model", "sonnet", "--autocompact", "400000", "--settings", ClaudeStart.TaskSettings, ClaudeStart.BypassInCycle, "--name=Fix the bar", ClaudeStart.FirstMessage(task)],
            ClaudeStart.Arguments(task, "sonnet"));
        Assert.Equal("opus", ClaudeStart.DefaultModel);
    }

    // Task 99dd709f: Claude Code's refusal of the bypass flag on a machine that never accepted its disclaimer is told
    // apart from other failures, and the retry's arguments are the start's own without that flag alone.
    [Fact]
    public void A_bypass_disclaimer_refusal_is_recognised_and_the_retry_drops_only_the_bypass_flag()
    {
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None);
        var arguments = ClaudeStart.Arguments(task, "opus");

        Assert.True(ClaudeStart.BypassRefused("claude exited with code 1.\n--bg with bypassPermissions requires accepting the disclaimer first. Run `claude --dangerously-skip-permissions` once interactively."));
        Assert.False(ClaudeStart.BypassRefused("claude exited with code 1.\nNot logged in."));
        Assert.Equal(arguments.Where(a => a != ClaudeStart.BypassInCycle), ClaudeStart.WithoutBypass(arguments));
        Assert.Equal(arguments.Count - 1, ClaudeStart.WithoutBypass(arguments).Count);
    }

    // Tasks 1dd62279 and bb2edec8: every start carries the 400K auto-compaction window, a recurring run's start (runsSkill) too, and
    // the resume does not: a bare resume keeps the start's options, and any flag on it would fork the session.
    [Fact]
    public void Every_start_carries_the_400K_auto_compaction_window()
    {
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None);

        new[] { ClaudeStart.Arguments(task, "opus"), ClaudeStart.Arguments(task, "fable", runsSkill: true) }
            .ToList()
            .ForEach(arguments => Assert.Equal("400000", arguments[arguments.ToList().IndexOf("--autocompact") + 1]));
        Assert.DoesNotContain("--autocompact", ManagerSession.ResumeArguments("abc"));
    }

    // Task 3ed1c569: the session is named after its task, so a window Claude Code titles (a console, a terminal without
    // Deskbar's profile) shows the task's title instead of a name made up from "Deskbar task <id>: ...". The "=" form keeps
    // a leading dash from reading as an option, and the name is the window's own text, without " · Claude".
    [Theory]
    [InlineData("გასვლა", "--name=გასვლა")]
    [InlineData("--force the build", "--name=force the build")]
    [InlineData("First line\nsecond line", "--name=First line")]
    [InlineData("a; b", "--name=a, b")]
    public void A_task_session_is_named_after_its_task(string title, string expected)
    {
        var arguments = ClaudeStart.Arguments(Task(taskId, title, Maybe<Guid>.None), "opus");

        Assert.Equal(expected, arguments[^2]);
        Assert.Equal(ClaudeStart.AttachTitle(title), ClaudeStart.SessionName(title) + ClaudeStart.TitleSuffix);
    }

    // A long title is cut as the window's title is, at 80 characters.
    [Fact]
    public void A_long_task_title_names_the_session_with_its_first_80_characters() =>
        Assert.Equal(new string('x', 80), ClaudeStart.SessionName(new string('x', 200)));

    // A blank title gives no --name at all, so Claude Code names the session itself, as before.
    [Fact]
    public void A_blank_task_title_gives_no_name() =>
        Assert.DoesNotContain(ClaudeStart.Arguments(Task(taskId, "   ", Maybe<Guid>.None), "opus"), a => a.StartsWith("--name"));

    // Task 1c9eefdf: only the manager shows up in the Claude phone app, so a task session starts with a settings layer
    // that holds Remote Control off. The JSON is exact because claude parses it: one key, a JSON false, no quotes on it.
    [Fact]
    public void A_task_session_starts_with_remote_control_held_off() =>
        Assert.Equal("""{"remoteControlAtStartup":false}""", ClaudeStart.RemoteControlOff);

    // Task d9c2b62c: a task session's commits and pull requests end with its model's name (*opus5.5*), never Claude
    // Code's "Generated with Claude Code" footer. The layer is parsed here as claude parses it, so a stray quote or brace
    // in the signature fails this test instead of every start; Remote Control stays held off in the same layer.
    [Fact]
    public void A_task_session_signs_its_commits_and_pull_requests_with_its_model()
    {
        using var settings = System.Text.Json.JsonDocument.Parse(ClaudeStart.TaskSettings);
        var root = settings.RootElement;
        var attribution = root.GetProperty("attribution");

        Assert.Equal(System.Text.Json.JsonValueKind.False, root.GetProperty("remoteControlAtStartup").ValueKind);
        Assert.Equal(ClaudeStart.ModelSignature, attribution.GetProperty("commit").GetString());
        Assert.Equal(ClaudeStart.ModelSignature, attribution.GetProperty("pr").GetString());
        Assert.DoesNotContain("Claude Code", ClaudeStart.ModelSignature);
    }

    // A session moved to a server resumes with the same layer, or its first commit there would sign as Claude Code.
    [Fact]
    public void A_session_moved_to_a_server_keeps_the_model_signature() =>
        Assert.Equal(ClaudeStart.TaskSettings,
            Deskbar.Core.Remote.SessionMove.ResumeArguments("abcd", "moved", "opus") is var arguments
                ? arguments[arguments.ToList().IndexOf("--settings") + 1] : "");

    [Theory]
    [InlineData("opus", "opus")]
    [InlineData("  fable ", "fable")]
    [InlineData("claude-opus-5-5", "claude-opus-5-5")]
    [InlineData("claude-sonnet-5-5[1m]", "claude-sonnet-5-5[1m]")]
    public void A_model_name_is_an_alias_or_a_full_name(string given, string expected) =>
        Assert.Equal(expected, ClaudeStart.Model(given).Value);

    // What `claude` could read as another argument never reaches its command line.
    [Theory]
    [InlineData("")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("opus --resume x")]
    [InlineData("opus\"")]
    public void Anything_else_is_not_a_model_name(string given) =>
        Assert.True(ClaudeStart.Model(given).IsFailure);

    static TaskSession Session(string id, string folder, int minutes) =>
        new(id, folder, t0.AddMinutes(minutes), Maybe<DateTimeOffset>.None);

    static TaskItem Task(Guid id, string title, Maybe<Guid> workspace, string statusLine = "", params TaskSession[] sessions) =>
        new(id, title, workspace, TaskStatus.InProgress, statusLine, Maybe<string>.None, t0, t0, t0, sessions, []);

    static TaskBoard Board(params TaskItem[] tasks) => new(tasks);

    // The ask to give a long title a few words (task e487e2e6), as it ends the first message when the user turned on
    // "Let Claude shorten a long title you typed" (AppState.ClaudeShortensTitles, Deskbar task 07485e7f).
    static string ShortenAsk(Guid id) =>
        $" Once joined, first give it a title of a few words: deskbar task rename {id} - (the title on stdin). "
        + "Deskbar keeps the user's words as the chat's first message.";

    static string JoinLine(Guid id) => $"Join this task (deskbar task join {id}{ClaudeStart.ShimWhere}) and start on it.";

    [Fact]
    public void The_first_message_names_the_task_and_asks_to_join_it()
    {
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None, "waiting for CI");

        Assert.Equal(
            $"Deskbar task {taskId}: Fix the bar\nwaiting for CI\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it.",
            ClaudeStart.FirstMessage(task));
    }

    // Deskbar task b3da6664: a new session on a task that has had one (started by a comment once none could be resumed,
    // or by the Start button) is told to read the thread first, since `task join` gives no text for settled comments.
    [Fact]
    public void A_task_that_had_a_session_tells_the_new_one_to_read_its_thread_first()
    {
        var gone = new TaskSession("old-session", @"E:\repos\TaskSpaces", t0, t0.AddHours(1));

        var message = ClaudeStart.FirstMessage(Task(taskId, "Fix the bar", Maybe<Guid>.None, "", gone));

        Assert.Equal(
            $"Deskbar task {taskId}: Fix the bar\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}). Earlier sessions worked on it: "
            + $"read its thread first (deskbar task show {taskId}), then carry on, starting with any comment of the user's that has no answer yet.",
            message);
        Assert.DoesNotContain("task show", ClaudeStart.FirstMessage(Task(taskId, "Fix the bar", Maybe<Guid>.None)));
    }

    static TaskComment Comment(Maybe<string> by, string markdown) => new(Guid.NewGuid(), by, t0, markdown);

    // Deskbar task b4e8c1ca: the user commented on a task before its first session started ("held tasks should be
    // differentiated for why they're being hold"), and the session's first message said only "join and start on it".
    // Now a first session on a task with a comment of the user's, or of the manager's, is told to start with them.
    [Theory]
    [InlineData(null)]
    [InlineData(TaskComment.ManagerAuthor)]
    public void A_first_session_on_a_task_commented_before_it_started_starts_with_the_comments(string? by)
    {
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None) with { Comments = [Comment(Maybe.From(by!), "and the tray too")] };

        Assert.Equal(
            $"Deskbar task {taskId}: Fix the bar\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it. "
            + "It has comments from before it started: read them in the thread of the join's reply first, and start with what they ask.",
            ClaudeStart.FirstMessage(task));
    }

    // Deskbar's own lines and a session's comments are not the user's words, so they leave the plain join line.
    [Theory]
    [InlineData(TaskComment.DeskbarAuthor)]
    [InlineData("some-session")]
    public void A_comment_not_from_the_user_leaves_the_plain_join_line(string by)
    {
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None) with { Comments = [Comment(by, "Resumed by Deskbar at 10:00")] };

        Assert.EndsWith("\n" + JoinLine(taskId), ClaudeStart.FirstMessage(task));
    }

    // A comment the user folded away (settled) asks nothing, and the join reply gives no text for it.
    [Fact]
    public void A_settled_comment_leaves_the_plain_join_line()
    {
        var settled = Comment(Maybe<string>.None, "never mind") with { Settled = t0 };
        var task = Task(taskId, "Fix the bar", Maybe<Guid>.None) with { Comments = [settled] };

        Assert.EndsWith("\n" + JoinLine(taskId), ClaudeStart.FirstMessage(task));
    }

    // Review of task b4e8c1ca: behind a skill's line everything is the skill's arguments, so a task titled with a skill
    // keeps the plain join line even with comments; the join reply still carries their text.
    [Fact]
    public void A_skill_title_keeps_the_plain_join_line_with_comments()
    {
        var task = Task(taskId, "/refresh-pr 245", Maybe<Guid>.None) with { Comments = [Comment(Maybe<string>.None, "look")] };

        var message = ClaudeStart.FirstMessage(task, runsSkill: true);

        Assert.StartsWith("/refresh-pr 245\n\n", message);
        Assert.EndsWith("\n" + JoinLine(taskId), message);
    }

    // A commented task with a long title keeps its pointer to the comments whole under the cap, and asks for no rename
    // (Deskbar task 07485e7f: a title the user typed is kept).
    [Fact]
    public void A_commented_task_with_a_long_title_keeps_the_whole_line()
    {
        var task = Task(taskId, new string('x', 2000), Maybe<Guid>.None) with { Comments = [Comment(Maybe<string>.None, "look")] };

        var message = ClaudeStart.FirstMessage(task);

        Assert.True(message.Length <= 1000);
        Assert.EndsWith("start with what they ask.", message);
        Assert.DoesNotContain("rename", message);
    }

    // Review of task b3da6664: a task titled with a skill runs it on its first session only. A later one (a comment
    // started it, its session having expired) carries on from the thread instead of running the job again.
    [Fact]
    public void A_skill_title_runs_only_on_the_tasks_first_session()
    {
        var gone = new TaskSession("old-session", @"E:\repos\TaskSpaces", t0, t0.AddHours(1));
        var task = Task(taskId, "/refresh-pr 245", Maybe<Guid>.None);

        Assert.StartsWith("/refresh-pr 245\n", ClaudeStart.FirstMessage(task, runsSkill: true));
        Assert.StartsWith($"Deskbar task {taskId}: /refresh-pr 245\n", ClaudeStart.FirstMessage(task with { Sessions = [gone] }, runsSkill: true));
    }

    [Fact]
    public void The_first_message_leaves_out_an_empty_status_line()
    {
        Assert.Equal(
            $"Deskbar task {taskId}: Fix the bar\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it.",
            ClaudeStart.FirstMessage(Task(taskId, "Fix the bar", Maybe<Guid>.None, "")));
        Assert.Equal(
            $"Deskbar task {taskId}: Fix the bar\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it.",
            ClaudeStart.FirstMessage(Task(taskId, "Fix the bar", Maybe<Guid>.None, "   ")));
    }

    // Task 3a872301: a title that starts with a skill opens the message, so the session runs it; the join lines
    // follow and reach the skill as its arguments (measured with /humanizer).
    [Fact]
    public void A_title_that_starts_with_a_skill_opens_the_first_message()
    {
        var task = Task(taskId, "/refresh-pr 245", Maybe<Guid>.None);

        Assert.Equal(
            $"/refresh-pr 245\n\nDeskbar task {taskId}: /refresh-pr 245\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it.",
            ClaudeStart.FirstMessage(task, runsSkill: true));
    }

    [Fact]
    public void A_title_that_only_looks_like_a_path_is_not_a_skill()
    {
        var message = ClaudeStart.FirstMessage(Task(taskId, "/etc/hosts is wrong", Maybe<Guid>.None), runsSkill: true);

        Assert.StartsWith($"Deskbar task {taskId}: /etc/hosts is wrong", message);
    }

    [Fact]
    public void A_long_skill_title_still_fits_1000_characters_with_its_join_line()
    {
        var message = ClaudeStart.FirstMessage(Task(taskId, "/summary " + new string('x', 3000), Maybe<Guid>.None, new string('y', 500)), runsSkill: true);

        Assert.True(message.Length <= 1000);
        Assert.StartsWith("/summary xxx", message);
        Assert.EndsWith($"\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it.", message);
    }

    [Fact]
    public void A_task_not_added_yet_offers_its_workspaces_repos_then_its_editors()
    {
        var workspace = Guid.NewGuid();
        var board = Board(
            Task(Guid.NewGuid(), "older", workspace, "", Session("a", @"E:\repos\Old", 1)),
            Task(Guid.NewGuid(), "newer", workspace, "", Session("b", @"E:\repos\New\.claude\worktrees\topic", 5)),
            Task(Guid.NewGuid(), "elsewhere", Guid.NewGuid(), "", Session("c", @"E:\repos\Other", 9)));

        Assert.Equal([@"E:\repos\New", @"E:\repos\Old", @"E:\repos\Editor"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor", @"E:\repos\old"]));
    }

    // Task 6edcc65a, then fe32c1a1: the folder the user gave the workspace is the whole list. Nothing is guessed from
    // sessions or editors while it is set.
    [Fact]
    public void A_workspaces_own_folder_is_the_only_folder_of_a_task_not_added_yet()
    {
        var workspace = Guid.NewGuid();
        var board = Board(Task(Guid.NewGuid(), "older", workspace, "", Session("a", @"E:\repos\Old", 1)));

        Assert.Equal([@"E:\repos\Mine"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor"], @"E:\repos\Mine"));
        Assert.Equal([@"E:\repos\Old"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor"], @"E:\repos\Old"));
    }

    // The sort-out folder is hidden by the app on every guess; a task whose only session ran there must not start there.
    [Fact]
    public void A_hidden_newest_session_folder_is_not_the_tasks_folder()
    {
        var workspace = Guid.NewGuid();
        var sortOut = @"C:\state\sort-out";
        var task = Task(Guid.NewGuid(), "sorted", workspace, "", Session("a", sortOut, 1));
        var board = Board(task);

        var folders = ClaudeStart.Folders(task, board, [@"E:\repos\Editor"], neverStartIn: [sortOut]);

        Assert.DoesNotContain(folders, f => ClaudeStart.FolderKey(f).Equals(sortOut, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([@"E:\repos\Editor"], folders);
    }

    // With an older session in a real repo, a hidden newest session falls back to that repo.
    [Fact]
    public void A_hidden_newest_session_falls_back_to_the_next_newest_sessions_repo()
    {
        var workspace = Guid.NewGuid();
        var sortOut = @"C:\state\sort-out";
        var task = Task(Guid.NewGuid(), "sorted", workspace, "", Session("a", @"E:\repos\Real", 1), Session("b", sortOut, 2));

        Assert.Equal([@"E:\repos\Real"], ClaudeStart.Folders(task, Board(task), [], neverStartIn: [sortOut.ToUpperInvariant() + @"\"]));
    }

    // hidden is the user's "Don't offer this" guess list: a task whose session ran in such a repo still lives there.
    [Fact]
    public void A_session_in_a_user_hidden_repo_is_still_the_tasks_folder()
    {
        var task = Task(Guid.NewGuid(), "t", Guid.NewGuid(), "", Session("a", @"E:\repos\Hidden", 1));

        Assert.Equal([@"E:\repos\Hidden"], ClaudeStart.Folders(task, Board(task), [], hidden: [@"E:\repos\Hidden"]));
    }

    [Fact]
    public void A_free_task_does_not_guess_another_free_tasks_sort_out_folder()
    {
        var sortOut = @"C:\state\sort-out";
        var other = Task(Guid.NewGuid(), "other", Maybe<Guid>.None, "", Session("a", sortOut, 1));
        var board = Board(other);

        Assert.Equal([sortOut], ClaudeStart.NewTaskFolders(Maybe<Guid>.None, Maybe<Guid>.None, board, []));
        Assert.Empty(ClaudeStart.NewTaskFolders(Maybe<Guid>.None, Maybe<Guid>.None, board, [], hidden: [sortOut]));
    }

    // guessAnyway is what the Folders submenu asks with: the folder first, then the guesses, each folder once.
    [Fact]
    public void Guessing_anyway_lists_the_workspaces_folder_then_the_guesses()
    {
        var workspace = Guid.NewGuid();
        var board = Board(Task(Guid.NewGuid(), "older", workspace, "", Session("a", @"E:\repos\Old", 1)));

        Assert.Equal([@"E:\repos\Mine", @"E:\repos\Old", @"E:\repos\Editor"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor"], @"E:\repos\Mine",
                guessAnyway: true));
        Assert.Equal([@"E:\repos\Old", @"E:\repos\Editor"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor"], @"E:\repos\Old",
                guessAnyway: true));
    }

    // Hidden folders ("Don't offer this") leave the guesses, compared without case and trailing separators.
    [Fact]
    public void Hidden_folders_leave_the_guesses()
    {
        var workspace = Guid.NewGuid();
        var board = Board(Task(Guid.NewGuid(), "older", workspace, "", Session("a", @"E:\repos\Old", 1)));

        Assert.Equal([@"E:\repos\Editor"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor"],
                hidden: [@"e:\repos\old\"]));
        Assert.Equal([@"E:\repos\Mine", @"E:\repos\Editor"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [@"E:\repos\Editor"], @"E:\repos\Mine",
                hidden: [@"e:\repos\old\"], guessAnyway: true));
    }

    // A hidden folder is also left out as a parent's repo, but the workspace's own folder is never hidden.
    [Fact]
    public void Hidden_folders_never_remove_the_workspaces_own_folder()
    {
        var workspace = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var board = Board(Task(parent, "parent", workspace, "", Session("a", @"E:\repos\Old", 1)));

        Assert.Equal([@"E:\repos\Mine"],
            ClaudeStart.NewTaskFolders(workspace, parent, board, [], @"E:\repos\Mine", hidden: [@"E:\repos\Old"]));
        Assert.Equal([@"E:\repos\Mine"],
            ClaudeStart.NewTaskFolders(workspace, Maybe<Guid>.None, board, [], @"E:\repos\Mine", hidden: [@"e:\repos\mine\"]));
    }

    // A task that has had a session keeps starting at that session's repo: the workspace's folder is only the default
    // for work with no history.
    [Fact]
    public void A_task_with_a_session_ignores_the_workspaces_folder()
    {
        var task = Task(Guid.NewGuid(), "started", Guid.NewGuid(), "", Session("a", @"E:\repos\Old", 1));

        Assert.Equal([@"E:\repos\Old"], ClaudeStart.Folders(task, Board(task), [], @"E:\repos\Mine"));
    }

    [Fact]
    public void The_first_message_is_cut_to_1000_characters()
    {
        var message = ClaudeStart.FirstMessage(Task(taskId, new string('x', 3000), Maybe<Guid>.None, new string('y', 500)));

        Assert.Equal(1000, message.Length);
        // The ask to join is what makes the session take the task up, so it is the part that is never cut.
        Assert.EndsWith("\n" + JoinLine(taskId), message);
        Assert.StartsWith($"Deskbar task {taskId}: xxx", message);
    }

    // Deskbar task 07485e7f (the user: "i don't like automatic naming of tasks; if i gave it a title, keep it so i
    // recognize the task"). Task e487e2e6 asked for a few words in place of any title past 60 characters; a title he
    // typed is now never asked to be replaced, however long, with or without a brief below it.
    [Fact]
    public void A_title_the_user_typed_is_never_asked_to_be_renamed()
    {
        var title = "Please look at why the tasks panel jumps when I open a long chat, and then fix it";
        Assert.True(title.Length > 60);

        Assert.Equal($"Deskbar task {taskId}: {title}\nwaiting for CI\n{JoinLine(taskId)}",
            ClaudeStart.FirstMessage(Task(taskId, title, Maybe<Guid>.None, "waiting for CI")));
        new[] { "Fix the bar", new string('x', 61), new string('x', 81), new string('x', 900) }.ToList().ForEach(typed =>
        {
            Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(Task(taskId, typed, Maybe<Guid>.None)));
            Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(Task(taskId, typed, Maybe<Guid>.None) with { Description = "The brief." }));
        });
    }

    // Deskbar task 07485e7f (the user: "make keeping titles an option"): with the setting on, task e487e2e6's behaviour is
    // back. A title longer than 60 characters is a request, not a name, so the session is asked to give the task a few
    // words first. The ask follows the join line, because Deskbar keeps the user's words only on a task a session has
    // joined, and it counts in the 1000 characters: the title is what is cut.
    [Fact]
    public void A_long_title_asks_the_session_for_a_short_one_after_joining_when_the_setting_is_on()
    {
        var title = "Please look at why the tasks panel jumps when I open a long chat, and then fix it";
        Assert.True(title.Length > 60);

        var message = ClaudeStart.FirstMessage(Task(taskId, title, Maybe<Guid>.None, "waiting for CI"), shortenTitles: true);

        Assert.Equal($"Deskbar task {taskId}: {title}\nwaiting for CI\n{JoinLine(taskId)}{ShortenAsk(taskId)}", message);
        Assert.Contains($"deskbar task rename {taskId} -", message);
        Assert.True(message.IndexOf("rename", StringComparison.Ordinal) > message.IndexOf("deskbar task join", StringComparison.Ordinal));
    }

    // Deskbar task a642523f: a task made from a GitHub thread carries the thread's title behind the thread's name; it is a
    // colleague's name for the work, and a rename to a few words would drop the mark, so it is never asked to shorten.
    [Fact]
    public void A_task_made_from_a_github_thread_is_not_asked_to_be_shortened()
    {
        var title = "tools issue #4 Please look at why the tasks panel jumps when I open a long chat, and then fix it, and the tray too";
        var picked = new TaskIssue(new IssueLink("octo-org", "briefs", 4), IssueSide.Picked, null, false);
        var task = Task(taskId, title, Maybe<Guid>.None) with { Issues = [picked] };

        Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(task, shortenTitles: true));
    }

    [Fact]
    public void A_short_title_is_not_asked_to_be_shortened()
    {
        var sixty = new string('x', 60);

        Assert.Equal($"Deskbar task {taskId}: {sixty}\n{JoinLine(taskId)}", ClaudeStart.FirstMessage(Task(taskId, sixty, Maybe<Guid>.None), shortenTitles: true));
        Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(Task(taskId, "Fix the bar", Maybe<Guid>.None), shortenTitles: true));
        Assert.Contains("rename", ClaudeStart.FirstMessage(Task(taskId, new string('x', 61), Maybe<Guid>.None), shortenTitles: true));
    }

    // Task b329f56a: a session's `new`, `later`, `subtask` or `add` puts its brief in the description and keeps the
    // title within 80 characters, so such a title is a name, and is not asked to be shortened past 60; one with no
    // description, or longer than 80, still is (with the setting on).
    [Fact]
    public void A_title_kept_short_at_the_source_with_its_brief_below_is_not_asked_to_be_shortened()
    {
        var seventy = Task(taskId, new string('x', 70), Maybe<Guid>.None) with { Description = "The brief." };

        Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(seventy, shortenTitles: true));
        Assert.Contains("rename", ClaudeStart.FirstMessage(seventy with { Description = "" }, shortenTitles: true));
        Assert.Contains("rename", ClaudeStart.FirstMessage(seventy with { Title = new string('x', 81) }, shortenTitles: true));
    }

    [Fact]
    public void A_long_title_with_the_ask_stays_within_1000_characters_and_the_title_is_what_is_cut()
    {
        var message = ClaudeStart.FirstMessage(Task(taskId, new string('x', 900), Maybe<Guid>.None, new string('y', 300)), shortenTitles: true);

        Assert.True(message.Length <= 1000);
        Assert.EndsWith("\n" + JoinLine(taskId) + ShortenAsk(taskId), message);
        Assert.StartsWith($"Deskbar task {taskId}: xxx", message);
    }

    // The setting reaches the arguments `claude` is started with, not only the message.
    [Fact]
    public void The_setting_reaches_the_start_arguments()
    {
        var task = Task(taskId, new string('x', 100), Maybe<Guid>.None);

        Assert.DoesNotContain(ClaudeStart.Arguments(task, "opus"), a => a.Contains("rename"));
        Assert.Contains(ClaudeStart.Arguments(task, "opus", shortenTitles: true), a => a.Contains("rename"));
    }

    // Task 5d4aa972 (the user: "why didn't it rename the task from the screenshot?"): a task of a picture alone, titled
    // "Picture", is asked in its first message to be named, after the join line, and without the
    // "Deskbar keeps the user's words" sentence, since "Picture" is not his words. Once it has a real title, nothing is
    // asked; a "Picture" title with no picture in the description is a title he typed, and is left alone too.
    [Fact]
    public void A_picture_task_is_asked_for_a_title_in_its_first_message()
    {
        var picture = Task(taskId, "Picture", Maybe<Guid>.None) with { Description = "![image](task-images/t/1.png)" };
        var ask = $" Its title only stands in for its pictures, so once joined, read them and first give the task a title of a few words naming the work: deskbar task rename {taskId} - (the title on stdin).";

        Assert.Equal($"Deskbar task {taskId}: Picture\n{JoinLine(taskId)}{ask}", ClaudeStart.FirstMessage(picture));
        Assert.Contains(ask, ClaudeStart.FirstMessage(picture with { Title = "Pictures" }));
        Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(picture with { Title = "Sign-up code from the SMS" }));
        Assert.DoesNotContain("rename", ClaudeStart.FirstMessage(picture with { Description = "" }));
    }

    // A skill's title keeps its own text (the skill runs on it), and a scheduled run's title names its job: neither is asked
    // for a new title.
    [Fact]
    public void A_skill_title_and_a_scheduled_run_are_not_asked_to_rename_the_title()
    {
        var skill = ClaudeStart.FirstMessage(Task(taskId, "/summary " + new string('x', 100), Maybe<Guid>.None), runsSkill: true);
        Assert.DoesNotContain("rename", skill);

        var repeat = new TaskRepeat(TaskRepeats.Parse("every 1h 09:00-19:00").Value, "sonnet", @"E:\repos\TaskSpaces");
        var run = ClaudeStart.FirstMessage(Task(taskId, new string('x', 100), Maybe<Guid>.None) with { Repeat = repeat });
        Assert.DoesNotContain("rename", run);
    }

    [Fact]
    public void The_first_message_cut_never_splits_a_surrogate_pair()
    {
        var join = JoinLine(taskId);
        var room = 1000 - join.Length - 1;
        var prefix = $"Deskbar task {taskId}: ";
        // The emoji's high surrogate lands on the last kept character, so a plain cut would strand it.
        var title = new string('x', room - prefix.Length - 1) + "\U0001F600" + new string('y', 50);

        var message = ClaudeStart.FirstMessage(Task(taskId, title, Maybe<Guid>.None));

        Assert.True(message.Length <= 1000);
        Assert.EndsWith("\n" + join, message);
        Assert.DoesNotContain(message.Select((c, i) => (c, i)), p =>
            (char.IsHighSurrogate(p.c) && !(p.i + 1 < message.Length && char.IsLowSurrogate(message[p.i + 1])))
            || (char.IsLowSurrogate(p.c) && !(p.i > 0 && char.IsHighSurrogate(message[p.i - 1]))));
    }

    // Task 0b78269e (spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run starts"): a run's session
    // is told it is a scheduled run, how to join, when to comment, to finish with `task done` and to ask only when Petre
    // must act. The last block is kept whole however long the title, so the join command and the schedule always arrive.
    [Fact]
    public void A_recurring_task_starts_as_a_scheduled_run()
    {
        var repeat = new TaskRepeat(TaskRepeats.Parse("every 1h 09:00-19:00").Value, "sonnet", @"E:\repos\TaskSpaces");
        var task = Task(taskId, "Check the build", Maybe<Guid>.None) with { Repeat = repeat };

        var message = ClaudeStart.FirstMessage(task);

        Assert.StartsWith($"Deskbar task {taskId}: Check the build\n", message);
        Assert.Contains($"deskbar task join {taskId}", message);
        Assert.Contains("scheduled run", message);
        Assert.Contains("deskbar task done", message);
        Assert.Contains("deskbar task ask", message);
        Assert.Contains(repeat.Schedule.Label, message);
        Assert.DoesNotContain("and start on it", message);

        var lastLine = message[(message.LastIndexOf('\n') + 1)..];
        var cut = ClaudeStart.FirstMessage(task with { Title = new string('x', 2000) });

        Assert.True(cut.Length <= 1000);
        Assert.EndsWith("\n" + lastLine, cut);
    }

    // Final review, item 2. `task join` replies without the text of settled comments, so a run started by a comment is
    // told to read the thread with `task show` and answer anything posted since the last run, before the description's
    // job. And a background job or a monitor left running keeps the session listed busy, so every later
    // occurrence would skip: the run is told to leave none. The last line stays whole and under the cap with any schedule.
    [Theory]
    [InlineData("every 1h 09:00-19:00")]
    [InlineData("weekly wednesday 09:00")]
    [InlineData("every 24h 00:00-23:59")]
    public void A_scheduled_run_reads_the_thread_first_and_leaves_nothing_running(string schedule)
    {
        var repeat = new TaskRepeat(TaskRepeats.Parse(schedule).Value, "sonnet", @"E:\repos\TaskSpaces");
        var task = Task(taskId, "Check the build", Maybe<Guid>.None) with { Repeat = repeat };

        var message = ClaudeStart.FirstMessage(task);
        var lastLine = message[(message.LastIndexOf('\n') + 1)..];

        Assert.Contains($"deskbar task show {taskId}", lastLine);
        Assert.Contains("comment posted since the last run", lastLine);
        Assert.True(lastLine.IndexOf("task show", StringComparison.Ordinal) < lastLine.IndexOf("description", StringComparison.Ordinal));
        Assert.Contains("background", lastLine);
        Assert.Contains("monitor", lastLine);
        Assert.True(lastLine.Length < 1000);
    }

    [Fact]
    public void A_plain_task_starts_as_before() =>
        Assert.Equal(
            $"Deskbar task {taskId}: Fix the bar\nJoin this task (deskbar task join {taskId}{ClaudeStart.ShimWhere}) and start on it.",
            ClaudeStart.FirstMessage(Task(taskId, "Fix the bar", Maybe<Guid>.None) with { Repeat = Maybe<TaskRepeat>.None }));

    [Fact]
    public void A_task_with_sessions_starts_in_its_latest_sessions_folder()
    {
        var task = Task(taskId, "T", Maybe<Guid>.From(ws), "",
            Session("a", @"C:\repos\Old", 1), Session("b", @"C:\repos\New", 5), Session("c", @"C:\repos\Mid", 3));
        // Another task on the same workspace must not widen the list: a task that has sessions has its own folder.
        var sibling = Task(Guid.NewGuid(), "S", Maybe<Guid>.From(ws), "", Session("z", @"C:\repos\Sibling", 9));

        Assert.Equal([@"C:\repos\New"], ClaudeStart.Folders(task, Board(task, sibling), [@"C:\repos\Editor"]));
    }

    [Fact]
    public void A_task_with_sessions_starts_at_the_repo_not_in_an_old_worktree() =>
        Assert.Equal([@"C:\repos\Deskbar"],
            ClaudeStart.Folders(
                Task(taskId, "T", Maybe<Guid>.None, "", Session("a", @"C:\repos\Deskbar\.claude\worktrees\topic", 1)),
                Board(), []));

    [Fact]
    public void A_task_without_sessions_offers_its_workspaces_folders_latest_first()
    {
        var task = Task(taskId, "T", Maybe<Guid>.From(ws));
        var a = Task(Guid.NewGuid(), "A", Maybe<Guid>.From(ws), "", Session("1", @"C:\repos\One", 1), Session("2", @"C:\repos\Two\", 7));
        var b = Task(Guid.NewGuid(), "B", Maybe<Guid>.From(ws), "", Session("3", @"c:\repos\one", 4), Session("4", "", 8));
        var elsewhere = Task(Guid.NewGuid(), "E", Maybe<Guid>.From(otherWs), "", Session("5", @"C:\repos\Elsewhere", 9));

        // Two is latest (7), then One (its latest use is 4, the lower-case spelling is the same folder), and the
        // editor folders follow, minus the one already listed.
        var folders = ClaudeStart.Folders(task, Board(task, a, b, elsewhere), [@"C:\repos\ONE", @"C:\repos\Editor", ""]);

        Assert.Equal([@"C:\repos\Two\", @"c:\repos\one", @"C:\repos\Editor"], folders);
    }

    // Subtasks spec: a subtask with no session of its own offers its parent's latest session's repo first, since the
    // work most likely continues there; the workspace's folders follow as before.
    [Fact]
    public void A_subtask_without_sessions_offers_its_parents_repo_first()
    {
        var parent = Task(Guid.NewGuid(), "P", Maybe<Guid>.From(ws), "",
            Session("p1", @"C:\repos\Parent\.claude\worktrees\topic", 1), Session("p0", @"C:\repos\Older", 0));
        var task = Task(taskId, "T", Maybe<Guid>.From(ws)) with { ParentId = parent.Id };
        var other = Task(Guid.NewGuid(), "O", Maybe<Guid>.From(ws), "", Session("o", @"C:\repos\Other", 9));

        var folders = ClaudeStart.Folders(task, Board(task, parent, other), [@"C:\repos\Editor"]);

        Assert.Equal(@"C:\repos\Parent", folders[0]);
        Assert.Contains(@"C:\repos\Other", folders);
        Assert.Contains(@"C:\repos\Editor", folders);
    }

    [Fact]
    public void A_subtask_with_its_own_session_starts_in_its_own_repo()
    {
        var parent = Task(Guid.NewGuid(), "P", Maybe<Guid>.From(ws), "", Session("p1", @"C:\repos\Parent", 1));
        var task = Task(taskId, "T", Maybe<Guid>.From(ws), "", Session("t1", @"C:\repos\Own", 2)) with { ParentId = parent.Id };

        Assert.Equal([@"C:\repos\Own"], ClaudeStart.Folders(task, Board(task, parent), []));
    }

    [Fact]
    public void A_free_task_matches_only_other_free_tasks()
    {
        var task = Task(taskId, "T", Maybe<Guid>.None);
        var free = Task(Guid.NewGuid(), "F", Maybe<Guid>.None, "", Session("1", @"C:\repos\Free", 1));
        var bound = Task(Guid.NewGuid(), "B", Maybe<Guid>.From(ws), "", Session("2", @"C:\repos\Bound", 2));

        Assert.Equal([@"C:\repos\Free"], ClaudeStart.Folders(task, Board(task, free, bound), []));
    }

    [Theory]
    [InlineData(@"C:\repos\Deskbar\.claude\worktrees\topic", @"C:\repos\Deskbar")]
    [InlineData(@"C:\repos\Deskbar\.CLAUDE\Worktrees\topic\src", @"C:\repos\Deskbar")]
    [InlineData("C:/repos/Deskbar/.claude/worktrees/topic", "C:/repos/Deskbar")]
    [InlineData(@"C:\repos\Deskbar", @"C:\repos\Deskbar")]
    public void A_worktree_folder_maps_to_its_repo(string folder, string repo) =>
        Assert.Equal(repo, ClaudeStart.RepoOf(folder));

    [Fact]
    public void The_attach_window_command_is_exact()
    {
        var launch = ClaudeStart.AttachWindow("ab12cd34", @"C:\repos\Deskbar", "Fix the bar");

        Assert.Equal("wt.exe", launch.Program);
        Assert.Equal(
            ["-w", "new", "--title", "Fix the bar", "-p", "Deskbar Claude", "-d", @"C:\repos\Deskbar", "claude", "attach", "ab12cd34"],
            launch.Arguments);
        Assert.Equal(@"C:\repos\Deskbar", launch.WorkingDirectory);
    }

    // Task 9: wt reads its own command line, so a folder ending in a separator ("C:\repos\Deskbar\") would hand it a
    // quote escaped by that backslash. The folder goes without it; a drive's root keeps its own.
    [Theory]
    [InlineData(@"C:\repos\Deskbar\", @"C:\repos\Deskbar")]
    [InlineData("C:/repos/Deskbar/", "C:/repos/Deskbar")]
    [InlineData(@"C:\", @"C:\")]
    public void The_attach_window_passes_the_folder_without_a_trailing_separator(string folder, string passed)
    {
        var launch = ClaudeStart.AttachWindow("ab12cd34", folder, "T · Claude");

        Assert.Equal(passed, launch.Arguments[launch.Arguments.ToList().IndexOf("-d") + 1]);
    }

    // The window's title (Task 9 decision): the task's title cleaned for wt, then " · Claude". wt splits its command
    // line at ';', so each becomes ','; a leading '-' would read as an option; the title is cut to 80 characters; and a
    // title with line breaks gives its first line, the one the bar shows.
    [Theory]
    [InlineData("Fix the bar", "Fix the bar · Claude")]
    [InlineData("Fix; the bar;", "Fix, the bar, · Claude")]
    [InlineData(" --  dash first", "dash first · Claude")]
    [InlineData("First line\nsecond line", "First line · Claude")]
    public void The_attach_title_is_the_clean_title_and_Claude(string title, string expected) =>
        Assert.Equal(expected, ClaudeStart.AttachTitle(title));

    [Fact]
    public void The_attach_title_cuts_a_long_title_to_80_characters() =>
        Assert.Equal(new string('x', 80) + " · Claude", ClaudeStart.AttachTitle(new string('x', 120)));

    // Task 8d3cb8a2: a task's window carries the task's short id between the title and " · Claude", after the 80
    // character cut so a long title never pushes it off, and the window is found by that id whatever the task is called
    // now. It is still a session window (the bar's Claude icon), and another task's id never matches.
    [Fact]
    public void A_task_window_title_carries_the_task_id_and_is_found_by_it()
    {
        var id = Guid.Parse("8d3cb8a2-0bde-49e1-be08-dab37bddcf77");
        var other = Guid.Parse("11111111-2222-3333-4444-555555555555");

        Assert.Equal("Fix the bar · 8d3cb8a2 · Claude", ClaudeStart.AttachTitle("Fix the bar", id));
        Assert.Equal(new string('x', 80) + " · 8d3cb8a2 · Claude", ClaudeStart.AttachTitle(new string('x', 120), id));

        Assert.True(ClaudeStart.NamesTask(ClaudeStart.AttachTitle("a long title that a session renamed later", id), id));
        Assert.False(ClaudeStart.NamesTask(ClaudeStart.AttachTitle("Fix the bar", other), id));
        Assert.False(ClaudeStart.NamesTask(ClaudeStart.AttachTitle("Fix the bar"), id));
        Assert.False(ClaudeStart.NamesTask(null, id));
        Assert.True(ClaudeStart.IsSessionWindow(Terminal, ClaudeStart.AttachTitle("Fix the bar", id)));
    }

    // Task 153d9ac4: Open Claude on a "Running for" row passed the title to wt raw, and wt split it at its ';' into a
    // second command that failed to launch. The hosted window's title is cleaned as every session window's is, and the
    // wt command built from it carries no ';' at all.
    [Fact]
    public void A_hosted_window_title_has_no_semicolon_for_wt_to_split_at()
    {
        var title = ClaudeStart.HostedAttachTitle("DESKTOP-EUMPUNP", "Hosted sessions missing on both machines; server filter shows pinned");

        Assert.Equal("For DESKTOP-EUMPUNP: Hosted sessions missing on both machines, server filter sho · Claude", title);
        Assert.True(ClaudeStart.IsSessionWindow(Terminal, title));
        Assert.DoesNotContain(ClaudeStart.AttachWindow("7fcc05a3", @"D:\repos\x", title).Arguments, a => a.Contains(';'));
    }

    // "Open a terminal there so you can trust it?": plain `claude` in the folder, a new window, no profile, so Petre
    // answers the trust prompt himself.
    [Fact]
    public void The_trust_window_runs_plain_claude_in_the_folder()
    {
        var launch = ClaudeStart.TrustWindow(@"C:\repos\Deskbar\");

        Assert.Equal("wt.exe", launch.Program);
        Assert.Equal(["-w", "new", "-d", @"C:\repos\Deskbar", "claude"], launch.Arguments);
        Assert.Equal(@"C:\repos\Deskbar", launch.WorkingDirectory);
    }

    // Task dbe25323: on a machine whose PATH does not lead to claude, the windows run the claude.exe Deskbar found, as
    // one argument however many spaces its folder has (ArgumentList quotes it for wt).
    const string FoundClaude = @"C:\Users\some one\.local\bin\claude.exe";

    [Fact]
    public void The_attach_window_runs_the_claude_it_is_given() =>
        Assert.Equal(
            ["-w", "new", "--title", "T", "-p", "Deskbar Claude", "-d", @"C:\repos\Deskbar", FoundClaude, "attach", "ab12cd34"],
            ClaudeStart.AttachWindow("ab12cd34", @"C:\repos\Deskbar", "T", FoundClaude).Arguments);

    // Task f77ad68c: on a task's start the trust window's claude is the task's own session, its first message the join
    // line, one argument after claude. The line is a fixed sentence and the id, with nothing wt (';'), cmd (& | < >) or a
    // single-quoted PowerShell string (') would read.
    [Fact]
    public void The_trust_window_for_a_task_runs_its_session_on_the_join_line()
    {
        var id = Guid.Parse("f77ad68c-0037-4df0-9846-ce69a8371374");
        var join = ClaudeStart.TerminalJoin(id);

        Assert.Equal(["-w", "new", "-d", @"C:\repos\Deskbar", "claude", join], ClaudeStart.TrustWindow(@"C:\repos\Deskbar\", "claude", join).Arguments);
        Assert.Equal([join], ClaudeStart.TrustConsole(@"C:\repos\Deskbar\", "claude", join).Arguments);
        Assert.Contains($"deskbar task join {id}", join);
        Assert.DoesNotMatch("[;&|<>'\"]", join);
    }

    // Deskbar-reports #23: a session that never got the SessionStart briefing only had the bare `deskbar`, which is not on
    // the PATH for a direct download, so it could not join its task. Both join lines name the shim's path themselves.
    [Fact]
    public void Both_join_lines_say_where_the_shim_is()
    {
        var id = Guid.Parse("f77ad68c-0037-4df0-9846-ce69a8371374");

        Assert.Contains(@"%APPDATA%\Deskbar\deskbar.cmd", ClaudeStart.FirstMessage(Task(id, "Fix the bar", Maybe<Guid>.None)));
        Assert.Contains("\"$APPDATA/Deskbar/deskbar.cmd\"", ClaudeStart.FirstMessage(Task(id, "Fix the bar", Maybe<Guid>.None)));
        Assert.Contains(@"%APPDATA%\Deskbar\deskbar.cmd", ClaudeStart.TerminalJoin(id));
    }

    [Fact]
    public void The_trust_window_runs_the_claude_it_is_given() =>
        Assert.Equal(["-w", "new", "-d", @"C:\repos\Deskbar", FoundClaude], ClaudeStart.TrustWindow(@"C:\repos\Deskbar", FoundClaude).Arguments);

    // Task abfe1db8 (Windows Server 2022 has no Windows Terminal): the window on a session is then a console of
    // claude.exe's own, on `attach <short id>` in the folder (without its trailing separator), titled as the terminal's.
    [Fact]
    public void The_attach_console_runs_claude_attach_in_the_folder_with_the_title()
    {
        var launch = ClaudeStart.AttachConsole("ab12cd34", @"C:\repos\Deskbar\", "Fix the bar · Claude", FoundClaude);

        Assert.Equal(FoundClaude, launch.Program);
        Assert.Equal(["attach", "ab12cd34"], launch.Arguments);
        Assert.Equal(@"C:\repos\Deskbar", launch.WorkingDirectory);
        Assert.Equal("Fix the bar · Claude", launch.Title.GetValueOrDefault());
    }

    // The trust console runs plain claude and leaves the title to it, as the default profile does in Windows Terminal.
    [Fact]
    public void The_trust_console_runs_plain_claude_without_a_title()
    {
        var launch = ClaudeStart.TrustConsole(@"C:\repos\Deskbar\");

        Assert.Equal("claude", launch.Program);
        Assert.Empty(launch.Arguments);
        Assert.Equal(@"C:\repos\Deskbar", launch.WorkingDirectory);
        Assert.False(launch.Title.HasValue);
    }

    // Task 3641561d, "install claude code when start claude on this doesn't have claude installed": the install window
    // is a new Windows Terminal window in the folder running Windows PowerShell on an encoded script, so neither wt (which
    // splits commands at ';') nor the cmd hop of ProgramStarter re-reads a character of it, and -NoExit keeps the window
    // open on whatever the installer said.
    [Fact]
    public void The_install_window_runs_the_encoded_install_script_in_the_folder()
    {
        var launch = ClaudeStart.InstallWindow(@"C:\repos\Deskbar\");

        Assert.Equal("wt.exe", launch.Program);
        Assert.Equal(
            ["-w", "new", "-d", @"C:\repos\Deskbar", "powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-NoExit",
                "-EncodedCommand", ClaudeStart.Encoded(ClaudeStart.InstallScript)],
            launch.Arguments);
        Assert.Equal(@"C:\repos\Deskbar", launch.WorkingDirectory);
    }

    // Without Windows Terminal (task abfe1db8) the same PowerShell runs in a console of its own, with no title, so it is
    // expected by PowerShell's process name.
    [Fact]
    public void The_install_console_runs_the_same_powershell_without_a_title()
    {
        var launch = ClaudeStart.InstallConsole(@"C:\repos\Deskbar\");

        Assert.Equal("powershell.exe", launch.Program);
        Assert.Equal(ClaudeStart.InstallWindow(@"C:\repos\Deskbar").Arguments.Skip(5), launch.Arguments);
        Assert.Equal(@"C:\repos\Deskbar", launch.WorkingDirectory);
        Assert.False(launch.Title.HasValue);
    }

    // -EncodedCommand is base64 of the script's UTF-16LE bytes (PowerShell's own rule), and its alphabet has no ';', '&',
    // '|' or quote for wt or cmd to read.
    [Fact]
    public void The_encoded_script_is_base64_of_utf16()
    {
        var encoded = ClaudeStart.Encoded(ClaudeStart.InstallScript);

        Assert.Equal(ClaudeStart.InstallScript, System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(encoded)));
        Assert.Matches("^[A-Za-z0-9+/=]+$", encoded);
    }

    // The script fetches Claude Code's official installer into a file and runs THAT (an `exit` in a script run through
    // `irm | iex` would close the window before anyone could read why, measured), then runs the installed claude.exe so
    // the sign-in and the folder's trust prompt happen in the same window.
    [Fact]
    public void The_install_script_runs_the_official_installer_from_a_file_then_claude()
    {
        var script = ClaudeStart.InstallScript;

        Assert.Contains(ClaudeStart.InstallerUrl, script);
        Assert.Contains("-OutFile", script);
        Assert.DoesNotContain("iex", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"'.local\bin\claude.exe'", script);
        Assert.True(script.IndexOf(ClaudeStart.InstallerUrl, StringComparison.Ordinal) < script.IndexOf("& $claude", StringComparison.Ordinal));
    }

    // Task f77ad68c: from a task, the installed claude runs on the task's join line, so after the sign-in and the trust it
    // starts on the task; the plain script (no message) still ends on bare claude. A quote in a message is doubled, as
    // PowerShell escapes one inside single quotes.
    [Fact]
    public void The_install_script_for_a_task_runs_claude_on_its_join_line()
    {
        var join = ClaudeStart.TerminalJoin(Guid.Parse("f77ad68c-0037-4df0-9846-ce69a8371374"));

        Assert.Contains($"& $claude '{join}'", ClaudeStart.InstallScriptFor(join));
        Assert.Contains("  & $claude\n", ClaudeStart.InstallScript);
        Assert.Contains("& $claude 'it''s'", ClaudeStart.InstallScriptFor("it's"));
        Assert.Contains(ClaudeStart.Encoded(ClaudeStart.InstallScriptFor(join)), ClaudeStart.InstallWindow(@"C:\repos\Deskbar", join).Arguments);
        Assert.Contains(ClaudeStart.Encoded(ClaudeStart.InstallScriptFor(join)), ClaudeStart.InstallConsole(@"C:\repos\Deskbar", join).Arguments);
    }

    // CreateProcess gets one command line: the program always quoted (its folder can hold spaces), plain arguments as
    // they are, and an argument with a space or a quote quoted by the C runtime's rules.
    [Fact]
    public void The_console_command_line_quotes_the_program() =>
        Assert.Equal($"\"{FoundClaude}\" attach ab12cd34", ClaudeStart.CommandLine(ClaudeStart.AttachConsole("ab12cd34", @"C:\x", "T", FoundClaude)));

    [Theory]
    [InlineData("a b", "\"a b\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\a b\", "\"C:\\a b\\\\\"")]
    [InlineData(@"x\""y", "\"x\\\\\\\"y\"")]
    public void A_console_argument_with_spaces_or_quotes_is_quoted(string argument, string written) =>
        Assert.Equal("\"p\" " + written, ClaudeStart.CommandLine(new ConsoleLaunch("p", [argument], @"C:\", Maybe<string>.None)));

    // Windows Terminal is there when wt.exe is in a PATH folder, or as the execution alias its package puts in
    // %LOCALAPPDATA%\Microsoft\WindowsApps; Server 2022 has neither.
    [Fact]
    public void Windows_terminal_is_found_on_the_path() =>
        Assert.True(ClaudeStart.HasWindowsTerminal(@"C:\Windows; ""D:\tools\wt"" ", @"C:\Users\me\AppData\Local", f => f == @"D:\tools\wt\wt.exe"));

    [Fact]
    public void Windows_terminal_is_found_as_the_execution_alias_off_the_path() =>
        Assert.True(ClaudeStart.HasWindowsTerminal(@"C:\Windows", @"C:\Users\me\AppData\Local",
            f => f == @"C:\Users\me\AppData\Local\Microsoft\WindowsApps\wt.exe"));

    [Fact]
    public void Without_wt_exe_anywhere_there_is_no_windows_terminal() =>
        Assert.False(ClaudeStart.HasWindowsTerminal(@"C:\Windows;C:\Windows\System32", @"C:\Users\me\AppData\Local", f => !f.EndsWith("wt.exe")));

    // The folders of a workspace's VS Code windows are only names (EditorFolder.Of reads them from the titles); the spec
    // resolves them to full paths through the sessions' folders. A name no session's repo ends in cannot be started in
    // and is left out; the repo of a worktree session counts, so "Deskbar" finds C:\repos\Deskbar.
    [Fact]
    public void Editor_folders_resolve_to_full_paths_through_known_session_folders()
    {
        var a = Task(Guid.NewGuid(), "A", Maybe<Guid>.From(ws), "", Session("1", @"C:\repos\Deskbar\.claude\worktrees\topic", 1));
        var b = Task(Guid.NewGuid(), "B", Maybe<Guid>.From(otherWs), "", Session("2", @"E:\work\iam.ge", 2));

        Assert.Equal([@"C:\repos\Deskbar", @"E:\work\iam.ge"],
            ClaudeStart.EditorRepos(["deskbar", "iam.ge", "Unknown", "Deskbar"], Board(a, b)));
    }

    // Task 0bd79d0e: the bar draws Claude's icon on the window Deskbar opened on a session, which is told from every other
    // terminal window by the title AttachTitle gave it, since Windows Terminal draws all of its windows from one process.
    const string Terminal = @"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal_1.25.3131.0_x64__8wekyb3d8bbwe\WindowsTerminal.exe";

    [Fact]
    public void A_terminal_window_with_an_attach_title_is_a_session_window() =>
        Assert.True(ClaudeStart.IsSessionWindow(Terminal, ClaudeStart.AttachTitle("give claude sessions claude icon")));

    [Theory]
    [InlineData(Terminal, "Windows PowerShell")]                                          // a terminal running something else
    [InlineData(Terminal, "Claude Code")]                                                 // no suffix
    [InlineData(Terminal, "notes · Claude · draft")]                                      // the suffix is not at the end
    [InlineData(Terminal, null)]
    [InlineData(@"C:\Program Files\Microsoft VS Code\Code.exe", "fix the bar · Claude")]  // another app with such a title
    [InlineData(null, "fix the bar · Claude")]                                            // an elevated window: no readable path
    public void Any_other_window_is_not_a_session_window(string? processPath, string? title) =>
        Assert.False(ClaudeStart.IsSessionWindow(processPath, title));

    [Fact]
    public void The_terminal_is_matched_by_its_file_name_in_any_case() =>
        Assert.True(ClaudeStart.IsSessionWindow(@"D:\tools\terminal\windowsterminal.EXE", "x · Claude"));

    [Fact]
    public void The_first_claude_exe_on_the_path_is_the_executable()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\b\claude.exe", @"C:\Users\me\.local\bin\claude.exe" };

        Assert.Equal(@"D:\b\claude.exe",
            ClaudeStart.ExecutableIn(@"C:\Windows;  ""D:\b"" ;;C:\a", @"C:\Users\me", files.Contains).GetValueOrDefault());
    }

    [Fact]
    public void Without_one_on_the_path_the_native_install_folder_is_tried() =>
        Assert.Equal(@"C:\Users\me\.local\bin\claude.exe",
            ClaudeStart.ExecutableIn(null, @"C:\Users\me", f => f == @"C:\Users\me\.local\bin\claude.exe").GetValueOrDefault());

    // An npm install puts a claude.cmd on the PATH, which carries no icon, so only an exe counts.
    [Fact]
    public void A_claude_cmd_alone_is_no_executable() =>
        Assert.True(ClaudeStart.ExecutableIn(@"C:\npm", @"C:\Users\me", f => f == @"C:\npm\claude.cmd").HasNoValue);

    // THE WAIT AFTER A STOP (task 07603ada): measured 2026-12-06, a bare resume 0 or 1 s after `claude stop` forked a copy
    // that kept only `--model opus`, and 2 s and later did not. The wait stays well clear of the last gap that forked.
    [Fact]
    public void The_wait_after_a_stop_is_clear_of_the_gaps_that_forked() =>
        Assert.True(ClaudeStart.ResumeAfterStop >= TimeSpan.FromSeconds(4), $"ResumeAfterStop is {ClaudeStart.ResumeAfterStop}");
}
