using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// THE MEMORY INVESTIGATOR'S PURE HALF (spec docs/superpowers/specs/2026-12-05-memory-investigator-design.md, sections 3, 4
// and 6): the session's start arguments (the exact verb list and read rules of the plan's Global Constraints), its brief
// with the three endings, the task titles and the manager's alert wording. The App half (Task 6) only carries these out.
public sealed class MemoryInvestigatorTests
{
    static readonly DateTimeOffset t0 = new(2026, 12, 5, 10, 44, 0, TimeSpan.Zero);
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    const string Shim = "C:/State/deskbar.cmd";

    static TaskItem Task(string title = "Memory 10:44: 96% in use") =>
        new(id1, title, Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, t0, t0, t0, [], []);

    static UsageTrip Trip(string signal, string summary = "96% in use") => new(t0, signal, summary);

    static IReadOnlyList<string> Args() =>
        MemoryInvestigator.StartArguments("sonnet", @"C:\State\deskbar.cmd", [@"C:\Users\u", @"C:\repos\a"],
            @"C:\State\memory-investigator", "the brief");

    static IReadOnlyList<string> Between(IReadOnlyList<string> args, string from, string to) =>
        args.Skip(args.ToList().IndexOf(from) + 1).TakeWhile(a => a != to).ToList();

    [Fact]
    public void StartArguments_allow_exactly_the_spec_verbs()
    {
        var allowed = Between(Args(), "--allowedTools", "--disallowedTools");
        var verbs = new[] { "task show", "task comment", "task ask", "task status-line", "task done", "task add", "task close",
            "task link", "memory processes", "memory stop", "memory alert",
            // Task 3b07b250: its own reports of Deskbar's bugs (the brief's InvestigatorReportLine).
            "report" };

        verbs.ToList().ForEach(verb => Assert.Contains($"Bash({Shim} {verb}:*)", allowed));
        Assert.Contains("Bash(claude agents --json)", allowed);
        // The investigator never starts a task or raises a usage alert; those are other roles'.
        Assert.DoesNotContain(allowed, a => a.Contains("task start", StringComparison.Ordinal));
        Assert.DoesNotContain(allowed, a => a.Contains("usage alert", StringComparison.Ordinal));
        // Every Bash rule is one of the verbs or the agents listing: nothing else runs.
        Assert.Equal(verbs.Length + 1, allowed.Count(a => a.StartsWith("Bash(", StringComparison.Ordinal)));
        Assert.DoesNotContain(allowed, a => a.StartsWith("Edit", StringComparison.Ordinal) || a.StartsWith("Write", StringComparison.Ordinal));
    }

    [Fact]
    public void StartArguments_scope_reads_to_the_given_roots_and_deny_credentials()
    {
        var args = Args();
        var allowed = Between(args, "--allowedTools", "--disallowedTools");
        var disallowed = Between(args, "--disallowedTools", "--");

        // Read, Glob and Grep per root, in the path form Claude Code matches (PicturesRule's).
        var readRule = ManagerSession.PicturesRule(@"C:\Users\u");
        Assert.Contains(readRule, allowed);
        Assert.Contains(readRule.Replace("Read(", "Glob("), allowed);
        Assert.Contains(readRule.Replace("Read(", "Grep("), allowed);
        Assert.Contains(ManagerSession.PicturesRule(@"C:\repos\a").Replace("Read(", "Grep("), allowed);
        // Its own folder is readable too.
        Assert.Contains(ManagerSession.PicturesRule(@"C:\State\memory-investigator"), allowed);
        Assert.Contains("Read(~/.claude/.credentials.json)", disallowed);
        Assert.Contains("Read(**/.env*)", disallowed);
        ManagerSession.DisallowedTools.ToList().ForEach(tool => Assert.Contains(tool, disallowed));
    }

    [Fact]
    public void StartArguments_use_strict_mcp_config_and_dontAsk()
    {
        var args = Args();

        Assert.Equal(["--bg", "--model", "sonnet"], args.Take(3));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("dontAsk", args[args.ToList().IndexOf("--permission-mode") + 1]);
        Assert.Contains($"--name={MemoryInvestigator.Name}", args);
        Assert.Equal(["--", "the brief"], args.TakeLast(2));
    }

    [Fact]
    public void Brief_names_the_task_the_shim_and_the_three_endings()
    {
        var brief = MemoryInvestigator.Brief(Task(), Trip(MemoryInvestigations.BusySignal), Shim, TimeZoneInfo.Utc);

        Assert.Contains("task 11111111 \"Memory 10:44: 96% in use\"", brief);
        Assert.Contains($"tripped {MemoryInvestigations.BusySignal} at 10:44", brief);
        Assert.Contains($"{Shim} task show 11111111", brief);
        Assert.Contains($"{Shim} memory processes", brief);
        Assert.Contains("memory stop <pid> --session <id>", brief);
        Assert.Contains("memory alert - --session <id>", brief);
        Assert.Contains("task ask - --session <id>", brief);
        Assert.Contains("task done --session <id>", brief);
        Assert.Contains("at most three numbered options", brief);
        Assert.Contains("never a whole large file", brief);
        Assert.Contains("never edit a file, touch git, change a setting", brief);
    }

    [Fact]
    public void Brief_limits_approved_to_the_users_choice()
    {
        var brief = MemoryInvestigator.Brief(Task(), Trip(MemoryInvestigations.BusySignal), Shim, TimeZoneInfo.Utc);

        Assert.Contains("name the pids", brief);
        Assert.Contains("memory stop <pid> --approved", brief);
        Assert.Contains("only for what the user chose", brief);
        // The pipe sends every --session form to the session's own task forms, which have no close arm, so the close the
        // user may pick must be written without --session (as the usage brief writes it) or it is refused.
        Assert.Contains($"{Shim} task close <task id> --stop-claude`", brief);
        Assert.DoesNotContain("--stop-claude --session", brief);
    }

    // Task 3b07b250: every briefing invites reports of Deskbar's own bugs, and says they get filed and fixed.
    [Fact]
    public void Brief_invites_reports_of_deskbars_own_bugs()
    {
        var brief = MemoryInvestigator.Brief(Task(), Trip(MemoryInvestigations.BusySignal), Shim, TimeZoneInfo.Utc);

        Assert.Contains(SessionBriefing.InvestigatorReportLine(Shim), brief);
        Assert.Contains($"`{Shim} report - --session <your session id>`", brief);
        Assert.Contains("report it unasked, once", brief);
        Assert.Contains("filed and fixed", brief);
    }

    // Task 26df738f: this session linked a task it added as http://deskbar/task/<id>, a form it made up. The brief now
    // sends it to `task link`, which its allow list carries.
    [Fact]
    public void Brief_says_how_to_link_a_task()
    {
        var brief = MemoryInvestigator.Brief(Task(), Trip(MemoryInvestigations.BusySignal), Shim, TimeZoneInfo.Utc);

        Assert.Contains(TaskLink.BriefLine(Shim), brief);
        Assert.Contains($"`{Shim} task link <task id>`", brief);
        Assert.Contains("https://deskbar.app/task#", brief);
        // The --session form of task link is refused (the session task forms have no link arm), so the line says so.
        Assert.Contains("task link takes no --session", brief);
    }

    [Fact]
    public void Titles_for_each_signal()
    {
        Assert.Equal("Memory 10:44: 96% in use",
            MemoryInvestigator.Title(Trip(MemoryInvestigations.BusySignal), TimeZoneInfo.Utc));
        Assert.Equal("Memory 10:44: a command stopped for low memory",
            MemoryInvestigator.Title(Trip(MemoryInvestigations.ReapSignal, "x"), TimeZoneInfo.Utc));
        Assert.Equal("Memory 10:44: by hand",
            MemoryInvestigator.Title(Trip(UsageTrip.Manual, "by hand"), TimeZoneInfo.Utc));
    }

    [Fact]
    public void The_session_start_line_and_folder_follow_the_usage_investigators_shape()
    {
        Assert.Contains("--session abc", MemoryInvestigator.SessionStartLine("abc"));
        var folder = MemoryInvestigator.FolderIn(@"C:\State");
        Assert.True(MemoryInvestigator.IsInvestigator(@"C:\State\memory-investigator", folder, p => p));
        Assert.False(MemoryInvestigator.IsInvestigator(@"C:\State\usage-investigator", folder, p => p));
        Assert.False(MemoryInvestigator.IsInvestigator(@"C:\State\memory-investigator", "", p => p));
    }

    // --- a new alarm replaces the earlier open ones (2026-12-17: five stacked in the task list) ---

    static readonly Guid[] Ids = Enumerable.Range(1, 7).Select(i => Guid.Parse($"aaaaaaaa-0000-0000-0000-00000000000{i}")).ToArray();

    static TaskItem TaskWith(Guid id, TaskStatus status) => Task() with { Id = id, Status = status };

    static UsageInvestigation Record(Guid id) => new(id, MemoryInvestigations.BusySignal, t0);

    [Fact]
    public void Replaced_returns_the_open_tasks_and_skips_done_closed_and_gone_ones()
    {
        var board = new TaskBoard([
            TaskWith(Ids[0], TaskStatus.InProgress), TaskWith(Ids[1], TaskStatus.WaitingOnYou), TaskWith(Ids[2], TaskStatus.Backlog),
            TaskWith(Ids[3], TaskStatus.Done), TaskWith(Ids[4], TaskStatus.Closed)]);

        var replaced = MemoryInvestigations.Replaced(Ids.Take(7).Select(Record).ToList(), board);

        // Ids[5] and Ids[6] are in the records but no longer on the board.
        Assert.Equal(Ids.Take(3), replaced.Select(t => t.Id));
    }

    [Fact]
    public void Replaced_leaves_a_pinned_task_open()
    {
        var board = new TaskBoard([TaskWith(Ids[0], TaskStatus.WaitingOnYou) with { PinnedOnTop = true }]);

        Assert.Empty(MemoryInvestigations.Replaced([Record(Ids[0])], board));
    }

    [Fact]
    public void Replaced_leaves_a_snoozed_task_open()
    {
        var board = new TaskBoard([TaskWith(Ids[0], TaskStatus.WaitingOnYou) with { SnoozedUntil = t0.AddDays(1) }]);

        Assert.Empty(MemoryInvestigations.Replaced([Record(Ids[0])], board));
    }

    [Fact]
    public void Replaced_leaves_a_task_with_a_pull_request_open()
    {
        var board = new TaskBoard([TaskWith(Ids[0], TaskStatus.InProgress) with { PullRequests = [new PullRequestLink("AppifySheets", "Deskbar", 700)] }]);

        Assert.Empty(MemoryInvestigations.Replaced([Record(Ids[0])], board));
    }

    [Fact]
    public void Replaced_leaves_a_task_the_user_replied_to_but_takes_one_with_only_a_Deskbar_line_after_the_ask()
    {
        TaskComment Said(Maybe<string> by, int minutes) => new(Guid.NewGuid(), by, t0.AddMinutes(minutes), "text");
        var replied = TaskWith(Ids[0], TaskStatus.WaitingOnYou) with { Comments = [Said(Maybe<string>.None, 5)] };
        var lineOnly = TaskWith(Ids[1], TaskStatus.WaitingOnYou) with { Comments = [Said(TaskComment.DeskbarAuthor, 5)] };
        // The user's reply from BEFORE the ask answered an earlier question: it does not count.
        var earlier = TaskWith(Ids[2], TaskStatus.WaitingOnYou) with { Comments = [Said(Maybe<string>.None, -5)] };

        var replaced = MemoryInvestigations.Replaced([Record(Ids[0]), Record(Ids[1]), Record(Ids[2])], new TaskBoard([replied, lineOnly, earlier]));

        Assert.Equal([Ids[1], Ids[2]], replaced.Select(t => t.Id));
    }

    [Fact]
    public void Replaced_returns_each_task_once()
    {
        var board = new TaskBoard([TaskWith(Ids[0], TaskStatus.WaitingOnYou)]);

        var replaced = MemoryInvestigations.Replaced([Record(Ids[0]), Record(Ids[0])], board);

        Assert.Equal([Ids[0]], replaced.Select(t => t.Id));
    }

    [Fact]
    public void MemoryAlert_carries_the_finding_and_the_task_link()
    {
        var wake = ManagerWakes.MemoryAlert("a python server held 6.8 GB, stopped", Task());

        Assert.StartsWith($"{ManagerWakes.Prefix} Memory alert: a python server held 6.8 GB, stopped", wake);
        Assert.Contains("11111111", wake);
        Assert.Contains("Memory 10:44: 96% in use", wake);
        Assert.Contains("do not answer it yourself", wake);
    }
}
