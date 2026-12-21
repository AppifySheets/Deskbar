using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The manager session's pure rules (design: docs/superpowers/specs/2026-11-25-manager-session-design.md): which step a
// click takes, which folder is the manager's, and the exact claude arguments measured in the probe notes.
[Trait("Category", "WindowsOnly")]
public class ManagerSessionTests
{
    static readonly DateOnly today = new(2026, 11, 25);
    const string Id = "aaaaaaaa-1111-2222-3333-444444444444";
    const string Shim = "C:/Users/me/AppData/Roaming/Deskbar/deskbar.cmd";

    static ClaudeAgent Agent(string id, bool busy = false, string folder = @"C:\state\manager") =>
        new(id, id[..8], folder, true, busy, ManagerSession.Name);

    static Maybe<ManagerRecord> Stored(DateOnly day) => new ManagerRecord(Id, day);

    const string Other = "bbbbbbbb-1111-2222-3333-444444444444";
    const string Third = "cccccccc-1111-2222-3333-444444444444";

    // The manager folder, as ManagerActions tells it (ManagerSession.IsManager on the agent's folder).
    static bool InFolder(ClaudeAgent agent) => ManagerSession.IsManager(agent.Folder, @"C:\state\manager", Long);

    static string Long(string path) => path.Replace(@"PETRE~1.CHI", "petre.chitashvili");

    [Fact]
    public void Next_attaches_todays_listed_manager()
    {
        var agent = Agent(Id);
        var step = ManagerSession.Next(Stored(today), today, [agent], _ => true, InFolder);
        Assert.Equal(new ManagerStep.Attach(agent), step);
    }

    [Fact]
    public void Next_resumes_todays_unlisted_manager_with_transcript() =>
        Assert.Equal(new ManagerStep.Resume(Id), ManagerSession.Next(Stored(today), today, [], _ => true, InFolder));

    // Task 7e59e27c: Claude Code goes on listing an ended manager with no pid. Attaching to that row would make `claude
    // attach` wake it beside Deskbar; it is resumed like an unlisted one, and never claimed from the folder either.
    [Fact]
    public void Next_resumes_todays_manager_listed_without_a_process() =>
        Assert.Equal(new ManagerStep.Resume(Id),
            ManagerSession.Next(Stored(today), today, [Agent(Id) with { HasProcess = false }], _ => true, InFolder));

    [Fact]
    public void Next_starts_new_rather_than_stop_yesterdays_manager_listed_without_a_process() =>
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None),
            ManagerSession.Next(Stored(today.AddDays(-1)), today, [Agent(Id) with { HasProcess = false }], _ => true, InFolder));

    [Fact]
    public void Next_starts_new_when_todays_transcript_is_gone() =>
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None), ManagerSession.Next(Stored(today), today, [], _ => false, InFolder));

    [Fact]
    public void Next_starts_new_and_stops_yesterdays_idle_manager()
    {
        var agent = Agent(Id);
        var step = ManagerSession.Next(Stored(today.AddDays(-1)), today, [agent], _ => true, InFolder);
        Assert.Equal(new ManagerStep.StartNew(agent), step);
    }

    [Fact]
    public void Next_attaches_yesterdays_busy_manager()
    {
        var agent = Agent(Id, busy: true);
        var step = ManagerSession.Next(Stored(today.AddDays(-1)), today, [agent], _ => true, InFolder);
        Assert.Equal(new ManagerStep.Attach(agent), step);
    }

    [Fact]
    public void Next_starts_new_when_yesterdays_manager_is_not_listed() =>
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None),
            ManagerSession.Next(Stored(today.AddDays(-1)), today, [], _ => true, InFolder));

    // A session elsewhere is not the manager, so it is no reason not to start one.
    [Fact]
    public void Next_starts_new_when_nothing_stored() =>
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None),
            ManagerSession.Next(Maybe<ManagerRecord>.None, today, [Agent(Id, folder: @"C:\repos\x")], _ => true, InFolder));

    // THE FOLDER IS THE MANAGER'S IDENTITY (task review, Important). A start whose session was not listed in time stores
    // nothing; the session still runs in the manager folder. The next click must take it as today's manager, never
    // start a second Fable beside it that nothing would ever stop.
    [Fact]
    public void Next_claims_a_manager_in_the_folder_when_nothing_is_stored()
    {
        var orphan = Agent(Other);
        Assert.Equal(new ManagerStep.Claim(orphan), ManagerSession.Next(Maybe<ManagerRecord>.None, today, [orphan], _ => true, InFolder));
    }

    // The stored manager is gone from the list, but another session runs in its folder: that one is claimed, not the
    // stored one resumed beside it (nor a new one started when its transcript is gone).
    [Fact]
    public void Next_claims_another_manager_in_the_folder_when_the_stored_one_is_not_listed()
    {
        var orphan = Agent(Other);
        Assert.Equal(new ManagerStep.Claim(orphan), ManagerSession.Next(Stored(today), today, [orphan], _ => true, InFolder));
        Assert.Equal(new ManagerStep.Claim(orphan), ManagerSession.Next(Stored(today), today, [orphan], _ => false, InFolder));
        Assert.Equal(new ManagerStep.Claim(orphan), ManagerSession.Next(Stored(today.AddDays(-1)), today, [orphan], _ => true, InFolder));
    }

    // Several in the folder: the busy one first (it is the one at work), else the newest by its start time.
    [Fact]
    public void Next_claims_the_busy_one_first_else_the_newest()
    {
        var older = Agent(Other) with { StartedAt = DateTimeOffset.UnixEpoch.AddDays(1) };
        var newer = Agent(Third) with { StartedAt = DateTimeOffset.UnixEpoch.AddDays(2) };
        var busy = Agent(Other, busy: true) with { StartedAt = DateTimeOffset.UnixEpoch.AddDays(1) };

        Assert.Equal(new ManagerStep.Claim(newer), ManagerSession.Next(Maybe<ManagerRecord>.None, today, [older, newer], _ => true, InFolder));
        Assert.Equal(new ManagerStep.Claim(busy), ManagerSession.Next(Maybe<ManagerRecord>.None, today, [busy, newer], _ => true, InFolder));
    }

    // Only a background session is a manager Deskbar started. The trust terminal of the first start runs an interactive
    // `claude` in the manager folder; it is not claimed, since no window can be attached to it.
    [Fact]
    public void Next_does_not_claim_an_interactive_session_in_the_folder()
    {
        var trustTerminal = Agent(Other) with { Background = false, ShortId = Maybe<string>.None };
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None),
            ManagerSession.Next(Maybe<ManagerRecord>.None, today, [trustTerminal], _ => true, InFolder));
    }

    // While the stored manager is listed, the existing outcomes stand whatever else is in the folder.
    [Fact]
    public void Next_keeps_the_stored_managers_outcome_while_it_is_listed()
    {
        var stored = Agent(Id);
        var orphan = Agent(Other);
        Assert.Equal(new ManagerStep.Attach(stored), ManagerSession.Next(Stored(today), today, [orphan, stored], _ => true, InFolder));
        Assert.Equal(new ManagerStep.StartNew(stored), ManagerSession.Next(Stored(today.AddDays(-1)), today, [orphan, stored], _ => true, InFolder));
    }

    // --- a new day reuses yesterday's job (task b0a3537d) ------------------------------------------------------------

    const string Flags = "--bg\n--model\nfable";

    // Yesterday's record, started with Flags; its job is Id, its conversation `conversation` (Id until a /clear).
    static Maybe<ManagerRecord> Yesterday(string conversation = Id, string? flags = Flags) =>
        new ManagerRecord(conversation, today.AddDays(-1)) { ResumeId = Id, StartedWith = flags };

    // The job's row after a /clear: its short id is the job's, its session id the cleared conversation's.
    static ClaudeAgent JobRow(string conversation, bool running = true, bool busy = false) =>
        new ClaudeAgent(conversation, Id[..8], @"C:\state\manager", true, busy, ManagerSession.Name) { HasProcess = running };

    [Fact]
    public void Next_reuses_yesterdays_idle_job_and_stops_it_first()
    {
        var row = Agent(Id);
        Assert.Equal(new ManagerStep.Reuse(Id, Id, row, Flags), ManagerSession.Next(Yesterday(), today, [row], _ => true, InFolder, Flags));
    }

    [Fact]
    public void Next_reuses_an_ended_job_that_is_still_listed_without_stopping_it()
    {
        var row = Agent(Id) with { HasProcess = false };
        Assert.Equal(new ManagerStep.Reuse(Id, Id, Maybe<ClaudeAgent>.None, Flags),
            ManagerSession.Next(Yesterday(), today, [row], _ => true, InFolder, Flags));
    }

    // After a /clear the conversation has its own id, and the job is found by the short id the list keeps.
    [Fact]
    public void Next_reuses_a_cleared_job_by_its_short_id_and_names_its_current_conversation()
    {
        var row = JobRow(Other, running: false);
        Assert.Equal(new ManagerStep.Reuse(Id, Other, Maybe<ClaudeAgent>.None, Flags),
            ManagerSession.Next(Yesterday(Other), today, [row], _ => true, InFolder, Flags));
    }

    // A /clear typed in the manager or sent from the phone: the job runs under a conversation the record never heard of.
    // A new day clears it rather than claiming it into today; a busy one is still claimed, never stopped mid-turn.
    [Fact]
    public void Next_reuses_a_running_job_under_an_unknown_conversation_on_a_new_day_unless_busy()
    {
        var idle = JobRow(Third);
        Assert.Equal(new ManagerStep.Reuse(Id, Third, idle, Flags), ManagerSession.Next(Yesterday(Other), today, [idle], _ => true, InFolder, Flags));
        var busy = JobRow(Third, busy: true);
        Assert.Equal(new ManagerStep.Claim(busy), ManagerSession.Next(Yesterday(Other), today, [busy], _ => true, InFolder, Flags));
        // Today's record is not cleared: the click claims the job as before.
        Assert.Equal(new ManagerStep.Claim(idle),
            ManagerSession.Next(new ManagerRecord(Other, today) { ResumeId = Id, StartedWith = Flags }, today, [idle], _ => true, InFolder, Flags));
    }

    // Should the list ever show an ended row of the job beside its running one, the running one is the one stopped.
    [Fact]
    public void Reusable_prefers_the_jobs_running_row()
    {
        var ended = JobRow(Other, running: false);
        var running = JobRow(Third);
        Assert.Equal(running, ManagerSession.Reusable(Yesterday().Value, [ended, running], InFolder, Flags).Value);
    }

    [Fact]
    public void Next_starts_new_when_the_flags_changed_or_are_unknown()
    {
        var row = Agent(Id);
        Assert.Equal(new ManagerStep.StartNew(row), ManagerSession.Next(Yesterday(), today, [row], _ => true, InFolder, Flags + "\n--x"));
        Assert.Equal(new ManagerStep.StartNew(row), ManagerSession.Next(Yesterday(flags: null), today, [row], _ => true, InFolder, Flags));
        // A caller that passes no flags never reuses, as before task b0a3537d.
        Assert.Equal(new ManagerStep.StartNew(row), ManagerSession.Next(Yesterday(), today, [row], _ => true, InFolder));
    }

    // A job Claude Code no longer lists was removed, and a resume by its id would reopen its first conversation.
    [Fact]
    public void Next_starts_new_when_the_job_is_no_longer_listed() =>
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None), ManagerSession.Next(Yesterday(), today, [], _ => true, InFolder, Flags));

    [Fact]
    public void Next_still_attaches_yesterdays_busy_job_rather_than_clearing_it()
    {
        var row = Agent(Id, busy: true);
        Assert.Equal(new ManagerStep.Attach(row), ManagerSession.Next(Yesterday(), today, [row], _ => true, InFolder, Flags));
    }

    [Fact]
    public void Next_never_reuses_a_row_with_the_short_id_outside_the_manager_folder() =>
        Assert.Equal(new ManagerStep.StartNew(Maybe<ClaudeAgent>.None),
            ManagerSession.Next(Yesterday(), today, [Agent(Id, folder: @"C:\repos\x") with { HasProcess = false }], _ => true, InFolder, Flags));

    [Fact]
    public void JobId_is_the_resume_id_once_set_else_the_conversation()
    {
        Assert.Equal(Id, new ManagerRecord(Other, today) { ResumeId = Id }.JobId);
        Assert.Equal(Id[..8], new ManagerRecord(Other, today) { ResumeId = Id }.JobShortId);
        Assert.Equal(Other, new ManagerRecord(Other, today).JobId);
    }

    [Fact]
    public void A_record_with_another_job_or_flags_is_not_equal()
    {
        var record = new ManagerRecord(Id, today) { ResumeId = Id, StartedWith = Flags };
        Assert.Equal(record, record with { });
        Assert.NotEqual(record, record with { ResumeId = Other });
        Assert.NotEqual(record, record with { StartedWith = "x" });
    }

    // The flags are the start's arguments up to the first message, so the message never makes two starts differ.
    [Fact]
    public void StartFlags_are_the_start_arguments_without_the_first_message()
    {
        var flags = ManagerSession.StartFlags("b.md", Shim);
        Assert.Equal(string.Join("\n", ManagerSession.StartArguments("b.md", Shim, "anything").TakeWhile(a => a != "--")), flags);
        Assert.DoesNotContain(ManagerSession.FirstMessage, flags);
        Assert.NotEqual(flags, ManagerSession.StartFlags("b.md", Shim, asks: false));
    }

    [Fact]
    public void ClearArguments_are_a_bare_resume_by_the_job_with_clear() =>
        Assert.Equal(["--bg", "--resume", Id, "--", "/clear"], ManagerSession.ClearArguments(Id));

    [Fact]
    public void IsManager_matches_short_path_form() =>
        Assert.True(ManagerSession.IsManager(@"C:\Users\PETRE~1.CHI\x", @"C:\Users\petre.chitashvili\x", Long));

    [Fact]
    public void IsManager_is_true_for_a_subfolder_but_not_a_sibling_with_the_same_prefix()
    {
        Assert.True(ManagerSession.IsManager(@"C:\state\manager\.claude", @"C:\state\manager", Long));
        Assert.True(ManagerSession.IsManager("C:/STATE/manager/sub/", @"C:\state\manager\", Long));
        Assert.False(ManagerSession.IsManager(@"C:\state\manager2", @"C:\state\manager", Long));
        Assert.False(ManagerSession.IsManager(@"C:\state\manager2\sub", @"C:\state\manager", Long));
    }

    [Fact]
    public void IsManager_is_false_for_null_and_empty()
    {
        Assert.False(ManagerSession.IsManager(null, @"C:\state\manager", Long));
        Assert.False(ManagerSession.IsManager("", @"C:\state\manager", Long));
        Assert.False(ManagerSession.IsManager(@"C:\state\manager", "", Long));
    }

    [Fact]
    public void Others_drops_only_sessions_in_the_manager_folder()
    {
        var manager = Agent("bbbbbbbb-0000-0000-0000-000000000000");
        var other = Agent("cccccccc-0000-0000-0000-000000000000", folder: @"C:\repos\x");
        Assert.Equal([other], ManagerSession.Others([manager, other], @"C:\state\manager", Long));
    }

    [Fact]
    public void FolderIn_is_the_manager_folder_under_the_state_directory() =>
        Assert.Equal(Path.Combine(@"C:\state", "manager"), ManagerSession.FolderIn(@"C:\state"));

    [Fact]
    public void StartArguments_run_fable_in_the_background_with_the_briefing()
    {
        var args = ManagerSession.StartArguments(@"C:\state\manager-briefing.md", @"C:\Users\me\AppData\Roaming\Deskbar\deskbar.cmd").ToList();

        Assert.Equal("--bg", args[0]);
        Assert.Equal("fable", args[args.IndexOf("--model") + 1]);
        // Task 1dd62279: the manager compacts at 100K, the least claude takes; task sessions run to 400K (task bb2edec8).
        Assert.Equal("100000", args[args.IndexOf("--autocompact") + 1]);
        Assert.Contains("--strict-mcp-config", args);
        // Task 01e576f8: auto mode, whose paused-auto question reaches the manager's page (task 1e8c8b98's card).
        Assert.Equal("auto", args[args.IndexOf("--permission-mode") + 1]);
        // ...but only where Deskbar can show the question; otherwise refused as before, rather than waiting for good.
        var quiet = ManagerSession.StartArguments(@"C:\b.md", "C:/shim.cmd", asks: false).ToList();
        Assert.Equal("dontAsk", quiet[quiet.IndexOf("--permission-mode") + 1]);
        Assert.Equal(@"C:\state\manager-briefing.md", args[args.IndexOf("--append-system-prompt-file") + 1]);
        // The allow rule carries the shim's path with forward slashes, the one form measured to match.
        Assert.Equal($"Bash({Shim} task:*)", args[args.IndexOf("--allowedTools") + 1]);
        // Task c28ed674: `report` is the one other verb allowed, right after the task rule.
        Assert.Equal($"Bash({Shim} report:*)", args[args.IndexOf("--allowedTools") + 2]);
        // PowerShell is disallowed too: a Bash rule does not cover it.
        Assert.Contains("PowerShell", args);
        // Task 1c9eefdf: the manager is the one session with Remote Control, named so the phone app lists it by name.
        Assert.Equal(ManagerSession.Name, args[args.IndexOf("--remote-control") + 1]);
        Assert.DoesNotContain("--settings", args);
        Assert.Equal("--", args[^2]);
        Assert.Equal(ManagerSession.FirstMessage, args[^1]);
    }

    // Final review, item 2: every tool the spec and the briefing rule out is in --disallowedTools, between the flag and
    // the `--` that ends it: file, web, agent and timer tools, PowerShell, worktrees and artifacts (SendMessage is allowed since task eeb9a59f).
    [Fact]
    public void StartArguments_disallow_every_tool_the_manager_must_not_use()
    {
        var args = ManagerSession.StartArguments("b.md", Shim).ToList();
        var from = args.IndexOf("--disallowedTools") + 1;
        var disallowed = args.Skip(from).Take(args.IndexOf("--") - from).ToList();

        Assert.Equal(
            ["Edit", "Write", "NotebookEdit", "Agent", "WebFetch", "WebSearch", "Monitor", "PowerShell",
             "ScheduleWakeup", "CronCreate", "CronDelete", "Workflow", "EnterWorktree", "Artifact", "RemoteTrigger"],
            disallowed);
        // Task eeb9a59f: the manager may message other sessions (the user's Duet chat); the investigators may not.
        Assert.DoesNotContain("SendMessage", disallowed);
        Assert.Contains("SendMessage", ManagerSession.InvestigatorDisallowedTools);
    }

    // Task a30c951a: after the task and report rules come the read rules, one exact Bash rule per read verb on the shim's
    // forward-slash path, then Read, Grep and Glob bare, so any file reads without asking. None of the three is disallowed,
    // since a deny rule beats every allow rule.
    [Fact]
    public void StartArguments_allow_the_read_verbs_and_reading_any_file()
    {
        var args = ManagerSession.StartArguments("b.md", @"C:\Users\me\AppData\Roaming\Deskbar\deskbar.cmd").ToList();
        var from = args.IndexOf("--allowedTools") + 1;
        var allowed = args.Skip(from).Take(args.IndexOf("--disallowedTools") - from).ToList();

        Assert.Equal(
            // `gh issue create` (step 2 of the project assistant design): an assistant files a colleague's step as an issue.
            [$"Bash({Shim} task:*)", $"Bash({Shim} report:*)", "Bash(gh issue create:*)", "SendMessage", .. ManagerSession.ReadVerbs.Select(verb => $"Bash({Shim} {verb})"), "Read", "Grep", "Glob"],
            allowed);
        Assert.Contains($"Bash({Shim} usage)", allowed);
        Assert.Contains($"Bash({Shim} usage log:*)", allowed);
        var from2 = args.IndexOf("--disallowedTools") + 1;
        var disallowed = args.Skip(from2).Take(args.IndexOf("--") - from2).ToList();
        Assert.DoesNotContain("Read", disallowed);
        Assert.DoesNotContain("Grep", disallowed);
        Assert.DoesNotContain("Glob", disallowed);
    }

    // The probe (StartArguments' comment) measured that a bare rule is exact while ":*" takes anything after it. So a verb
    // that changes something when given a value must never carry ":*": `usage:*` would let the manager run
    // `usage investigate` (which starts a session) and `usage-alarm fast-burn off`. Only verbs that read in every form may.
    [Fact]
    public void ReadVerbs_that_take_a_value_to_change_something_are_exact()
    {
        var prefixed = ManagerSession.ReadVerbs.Where(verb => verb.EndsWith(":*")).ToList();

        Assert.Equal(["usage log:*", "goal list:*", "bookmark list:*"], prefixed);
        Assert.Contains("usage", ManagerSession.ReadVerbs);
        Assert.DoesNotContain(ManagerSession.ReadVerbs, verb => verb.StartsWith("task") || verb.StartsWith("usage investigate") || verb.StartsWith("usage alert"));
    }

    [Theory]
    [InlineData(@"C:\state\task-images", "Read(//c/state/task-images/**)")]
    [InlineData(@"D:\Deskbar dev\task-images\", "Read(//d/Deskbar dev/task-images/**)")]
    [InlineData("E:/x/task-images", "Read(//e/x/task-images/**)")]
    public void PicturesRule_is_the_posix_form_of_the_folder(string folder, string rule) =>
        Assert.Equal(rule, ManagerSession.PicturesRule(folder));

    [Fact]
    public void Briefing_tells_the_manager_it_may_Read_pictures()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains("![image](<path>) is a picture the user pasted: Read it.", text);
        Assert.DoesNotContain("file reading", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Task a30c951a: the manager is told it reads without asking, which usage verbs give it the figures, that reading
    // never makes the work its own, and to grep a transcript before reading a slice of it. Transcript reading left the
    // never-use list.
    [Fact]
    public void Briefing_lets_the_manager_read_but_never_do_the_work()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains("Reading runs without asking: Read, Grep and Glob on any file", text);
        Assert.Contains($"{Shim} usage (the five-hour window, the week and the pace, with why)", text);
        Assert.Contains($"{Shim} usage log [--since 2h]", text);
        Assert.Contains($"{Shim} machine-busy status", text);
        Assert.Contains("never to do a task's work", text);
        Assert.Contains("Grep a transcript before you Read it", text);
        Assert.DoesNotContain("transcript reading", text);
        // The review of task a30c951a: Read takes only absolute paths, so the trace log and the transcripts are spelt out.
        Assert.Contains(Path.Combine(Path.GetTempPath(), "deskbar-trace.log").Replace('\\', '/'), text);
        Assert.DoesNotContain("%TEMP%", text);
        Assert.DoesNotContain("~/.claude", text);
        // ...and a question the figures answer is not work to hand off, though "an investigation" still is.
        Assert.Contains("A question you can answer from the board, the usage figures or a transcript is not work: answer it yourself.", text);
        Assert.DoesNotContain("a look into something", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    [Fact]
    public void ResumeArguments_are_bare_because_flags_on_a_resume_fork_a_copy() =>
        Assert.Equal(["--bg", "--resume", Id], ManagerSession.ResumeArguments(Id));

    // Task fdfa49d9: the button's resume is the same bare resume with a prompt after `--` (not a flag), so it takes a turn.
    [Fact]
    public void ClickResumeArguments_are_the_bare_resume_with_a_prompt() =>
        Assert.Equal(["--bg", "--resume", Id, "--", ManagerSession.ResumedMessage], ManagerSession.ClickResumeArguments(Id));

    // Task de3fbdb6: only a comment that OPENS with the marker relays the user; a summary quoting him further down is the
    // manager's own.
    [Theory]
    [InlineData("The user says: rebase your prs\n\nFrom the manager: PR 653 conflicts.", true)]
    [InlineData("  \nThe user says: go", true)]
    [InlineData("PR 653 conflicts. The user says: rebase it", false)]
    [InlineData("the user says: lower case is not the marker", false)]
    public void RelaysUser_is_true_only_for_a_comment_opening_with_the_marker(string markdown, bool relays) =>
        Assert.Equal(relays, ManagerSession.RelaysUser(markdown));

    [Fact]
    public void Briefing_names_the_refused_verbs_and_the_quote_marker()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains($"{Shim} task overview", text);
        Assert.Contains($"{Shim} task show", text);
        Assert.Contains(ManagerSession.QuoteMarker, text);
        Assert.Contains("close", text);
        Assert.Contains("delete", text);
        Assert.Contains(ManagerSession.Refusal, text);
        Assert.Contains(ManagerSession.CommentRefusal, text);
        // Task a2e7022d: closing a Done task is allowed, and only on the user's word.
        Assert.Contains($"Only when the user tells you to: {Shim} task close <id> closes a task that is Done", text);
        Assert.Contains("Never use Monitor", text);
        // Final review, item 6: the other verbs are named as allowed, `<shim> task` prints them, and free text goes on
        // stdin with `-`, never quoted on the command line.
        Assert.Contains("start, flag, order, move, assign, add, rename, describe, and a subtask by add --parent", text);
        Assert.Contains($"{Shim} task prints them", text);
        Assert.Contains("Free text always goes on stdin with - in its place, never quoted on the command line.", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Task fd1fad6c: a task move chained with `; <shim> task show | grep` was blocked by auto mode's checker, though the
    // task rule covers the move alone. The briefing keeps every shim call on its own, nothing chained or piped after it,
    // and stays under the 40 line cap (the line was joined onto the stdin line, not added).
    [Fact]
    public void Briefing_keeps_each_shim_call_on_its_own()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains("One shim command per call, nothing chained or piped after it (no ;, && or | grep)", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Task 61e4d143: the manager's own question. The briefing names both verbs, and keeps the manager from relaying a
    // task's question, which already reaches the user (the 40 line cap is asserted above).
    // Task c28ed674: the manager may report a problem with Deskbar itself, only when asked, text on stdin.
    [Fact]
    public void Briefing_names_the_report_verb()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains($"{Shim} report -", text);
        // Task 3b07b250: what it finds wrong on its own goes unasked through the --session form, which sends no dump.
        Assert.Contains($"{Shim} report - --session <your session id>", text);
        Assert.Contains("report it unasked, once", text);
        Assert.Contains("filed and fixed", text);
    }

    [Fact]
    public void Briefing_names_the_managers_own_ask_and_answered()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains($"{Shim} task ask -", text);
        Assert.Contains($"{Shim} task answered", text);
        Assert.Contains("Never relay a task's own question", text);
        // Task c1c79bff: the relay wake while away is off, so the briefing no longer promises one. An answer the user
        // gives through the manager still goes back on the task with the quote marker. Still under the 40 line cap.
        Assert.DoesNotContain("while the user is away", text);
        Assert.Contains($"Their answer to a task's question you relayed goes on that task: task comment <id> - starting \"{ManagerSession.QuoteMarker}\"", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Step 2 (docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md): the briefing says what to do with a wake,
    // whose message ManagerWakes starts with "Deskbar wake." and marks a repeat hand-back AGAIN.
    [Fact]
    public void Briefing_says_what_a_Deskbar_wake_asks_for()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains("\"Deskbar wake.\"", text);
        Assert.Contains($"{Shim} task comment <id> -) to wake its session", text);
        Assert.Contains("A task marked AGAIN (its session stopped twice) gets no comment", text);
        Assert.Contains("on an UNREACHED one it starts a new session", text);
        Assert.DoesNotContain("Nothing runs on a timer", text);
    }

    // Task 6a87df67: "manager doesn't have to tell me each merge and needs you now", "tasks do it themselves already on
    // the bar". The briefing and the first message ask only for what the bar cannot show, and no longer for a list of
    // what waits on the user.
    [Fact]
    public void Briefing_and_first_message_leave_out_what_the_bar_already_shows()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains("Never repeat them in your reply", text);
        Assert.Contains("Report only what the bar cannot show", text);
        Assert.DoesNotContain("what waits on the user, oldest", text);
        Assert.DoesNotContain("Say what needs the user now", text);
        Assert.Contains("only what the bar does not show", ManagerSession.FirstMessage);
        Assert.DoesNotContain("What needs me now", ManagerSession.FirstMessage);
    }

    // Task 56b76f4a: "when asked to do the work, manager session should create a new task for it". The briefing turns
    // asked-for work into a task with a session started on it, by the shim's own add/describe/start verbs, and counts an
    // ask about the manager's own behaviour as Deskbar work rather than a memory note. Still under the 40 line cap.
    [Fact]
    public void Briefing_turns_asked_for_work_into_a_started_task()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains("When the user asks for work", text);
        Assert.Contains("it becomes a task: never do it, save", text);
        Assert.Contains("it to your memory or say it is not your job", text);
        Assert.Contains("Asks about how you behave count too: this briefing is Deskbar's code.", text);
        Assert.Contains("If an open task covers it, comment there, quoting the user.", text);
        Assert.Contains($"{Shim} task add - --workspace <name>", text);
        Assert.Contains("task describe <id> - quoting the user, then task start <id>.", text);
        Assert.Contains("If start names several folders,", text);
        Assert.Contains("if it knows none, use another task's folder on that workspace (task show), else ask.", text);
        // "note" would clash with the shim's help, which calls task add adding a note (review of task 56b76f4a).
        Assert.DoesNotContain("in a note", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Deskbar task daf85d2a: "always generate it inside the task so i can run it here". Merge commands go in a task's
    // question, where a command block has a Run button, never in the reply; asking again refreshes the workspace's one
    // merge-loop task. Both the manager's and a project assistant's briefing say so, still under the 40 line cap.
    [Theory]
    [InlineData(null)]
    [InlineData("iam.ge")]
    public void Briefing_puts_merge_commands_in_a_task_question(string? project)
    {
        var text = ManagerSession.Briefing(Shim, project);

        Assert.Contains("When they ask for merge commands (a merge loop), never write them in your reply", text);
        Assert.Contains("they go in a task's question, whose command block has a Run button.", text);
        Assert.Contains($"titled \"{project ?? "<project>"} PRs: merge loop\" exists, comment there, quoting the user;", text);
        Assert.Contains("otherwise task add one with that title", text);
        Assert.Contains($"{Shim} project merge-commands {project ?? "<project>"}", text);
        Assert.Contains("Nobody but the user merges.", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Deskbar task 1b38d16d: the manager and every project assistant are the single line to the user's Claude Duet chat.
    // Task sessions report through their tasks, the wake brings it, and the briefing says what to pass on, batched to one
    // message per wake and kept apart from the reply's rules. Still under the 40 line cap.
    [Theory]
    [InlineData(null)]
    [InlineData("iam.ge")]
    public void Briefing_makes_the_assistant_the_single_line_to_Duet(string? project)
    {
        var text = ManagerSession.Briefing(Shim, project);

        Assert.Contains("You alone write to the user's Claude Duet chat", text);
        Assert.Contains("task sessions never do, they report through their tasks and your wakes bring it.", text);
        Assert.Contains("one message per wake", text);
        // Deskbar-reports #174 and #175: by the address the user saved, read fresh, never by a name in ListAgents.
        Assert.Contains($"else what {Shim} duet-chat status prints; \"off\" means send nothing.", text);
        Assert.Contains("duet-chat status", ManagerSession.ReadVerbs);
        Assert.Contains("a session listed with Duet in its title is not it, never send there.", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    // Task fcdf47f1: "current is the task open in the inbox". The briefing says what the per-message line means and what
    // its absence means, still under the 40 line cap; the line itself names the task by short id and one-line title.
    [Fact]
    public void Briefing_says_current_task_is_the_one_open_in_the_inbox()
    {
        var text = ManagerSession.Briefing(Shim);

        Assert.Contains($"mean the one named after \"{ManagerSession.OpenTaskOpening}\"", text);
        Assert.Contains("with no such line none was open: ask which.", text);
        Assert.Contains("Never use Monitor", text);
        Assert.True(text.Split('\n').Length < 40);
    }

    static TaskItem OpenTask(string title) =>
        new(Guid.Parse("de6bb23e-0000-0000-0000-000000000000"), title, Maybe<Guid>.None, Deskbar.Core.Tasks.TaskStatus.InProgress, "",
            Maybe<string>.None, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [], []);

    [Fact]
    public void The_open_task_line_names_the_task_for_the_users_message_only()
    {
        var task = OpenTask("add file download");

        var line = ManagerSession.OpenTaskLine(Maybe.From("why still a question mark"), Maybe.From(task));

        Assert.Equal($"{ManagerSession.OpenTaskOpening} de6bb23e \"add file download\". "
                     + "\"Current task\", \"this task\" or \"the open task\" in the message means this one.", line.Value);
        Assert.True(ManagerSession.OpenTaskLine(Maybe.From($"{ManagerWakes.Prefix} Since your last look:"), Maybe.From(task)).HasNoValue);
        Assert.True(ManagerSession.OpenTaskLine(Maybe.From(ManagerSession.FirstMessage), Maybe.From(task)).HasNoValue);
        Assert.True(ManagerSession.OpenTaskLine(Maybe.From("hi"), Maybe<TaskItem>.None).HasNoValue);
    }

    [Fact]
    public void The_open_task_line_keeps_a_long_title_to_one_short_line()
    {
        var line = ManagerSession.OpenTaskLine(Maybe.From("hi"), Maybe.From(OpenTask("first line\nsecond " + new string('x', 200)))).Value;

        Assert.DoesNotContain("\n", line);
        Assert.Contains("\"first line second xxx", line);
        Assert.Contains("…\"", line);
    }

    // Review of the branch: a cut that falls inside an emoji steps back over its surrogate pair.
    [Fact]
    public void The_open_task_line_never_splits_an_emoji()
    {
        var line = ManagerSession.OpenTaskLine(Maybe.From("hi"), Maybe.From(OpenTask(new string('x', 78) + "😀 tail"))).Value;

        Assert.Contains($"\"{new string('x', 78)}…\"", line);
    }

    // Task f171bca6: the manager's own window (violet icon and ring, glow, pinned to every desktop) is the Windows Terminal
    // window titled "Deskbar manager · Claude", and no task session's window is.
    const string Terminal = @"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal_1.25.3131.0_x64__8wekyb3d8bbwe\WindowsTerminal.exe";

    [Fact]
    public void The_terminal_window_titled_for_the_manager_is_the_manager_window()
    {
        Assert.Equal("Deskbar manager · Claude", ManagerSession.WindowTitle);
        Assert.True(ManagerSession.IsWindow(Terminal, ManagerSession.WindowTitle));
    }

    [Theory]
    [InlineData(Terminal, "fix the bar · Claude")]                                            // a task's session window
    [InlineData(Terminal, "Deskbar manager")]                                                 // no suffix: not a session window
    [InlineData(Terminal, "Deskbar manager · Claude · old")]
    [InlineData(@"C:\Program Files\Microsoft VS Code\Code.exe", "Deskbar manager · Claude")]  // another app with the title
    [InlineData(null, "Deskbar manager · Claude")]
    [InlineData(Terminal, null)]
    public void Any_other_window_is_not_the_manager_window(string? processPath, string? title) =>
        Assert.False(ManagerSession.IsWindow(processPath, title));

    // The manager's one session, as ManagerActions builds it for a message (its folder, no join time).
    static TaskSession ManagerTaskSession() => new(Id, @"C:\state\manager", DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);

    // Task 302a3760: a message typed on the manager's page while the Manager click was still starting the manager went out
    // a second after the start, before Claude Code had written the new session's jsonl. The comment roads read that as
    // "no session can be resumed" and dropped the message. A manager that runs and has no transcript yet is starting: the
    // message waits in its inbox, idle (the start's first prompt not begun) or busy, waiter lapsed or not.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Road_keeps_a_message_for_a_starting_manager_in_its_inbox(bool busy, bool lapsed) =>
        Assert.Equal(new WakePlan.Inbox(Id),
            ManagerSession.Road(ManagerTaskSession(), [Agent(Id, busy)], _ => false, _ => lapsed));

    // Not running and no transcript: nothing to resume, so the comment roads' Nothing stands (a click starts a new one).
    [Fact]
    public void Road_without_a_transcript_or_a_process_resumes_nothing()
    {
        Assert.IsType<WakePlan.Nothing>(ManagerSession.Road(ManagerTaskSession(), [], _ => false, _ => true));
        Assert.IsType<WakePlan.Nothing>(
            ManagerSession.Road(ManagerTaskSession(), [Agent(Id) with { HasProcess = false }], _ => false, _ => true));
    }

    // With its transcript the roads are the comment roads' own: an idle background manager whose waiter lapsed is stopped
    // and resumed with the message, one with a live waiter gets it in its inbox, one not running is resumed.
    [Fact]
    public void Road_with_a_transcript_takes_the_comment_roads()
    {
        var session = ManagerTaskSession();

        Assert.Equal(new WakePlan.StopThenResume(session, Id[..8]), ManagerSession.Road(session, [Agent(Id)], _ => true, _ => true));
        Assert.Equal(new WakePlan.Inbox(Id), ManagerSession.Road(session, [Agent(Id)], _ => true, _ => false));
        Assert.Equal(new WakePlan.Resume(session), ManagerSession.Road(session, [], _ => true, _ => true));
    }
}
