using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// When a project's assistant is woken (AssistantWakes, step 2 of the project assistant design), how the inspector's findings
// are shared out between projects (TaskInspection.Route), and the assistant's name, window and briefing (ManagerSession).
public class AssistantWakesTests
{
    static readonly DateTimeOffset At = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid Workspace = Guid.NewGuid();

    static TaskItem Task(string title = "a task") =>
        new(Guid.NewGuid(), title, Maybe.From(Workspace), TaskStatus.InProgress, "", Maybe<string>.None, At, At, At, [], []);

    static TaskItem Asking(string question, string title = "asks") => Task(title) with { Question = question };

    static AssistantWake Plan(AssistantWatch? watch, IEnumerable<TaskItem> tasks, DateTimeOffset now, IReadOnlyCollection<Guid>? permissions = null,
        IReadOnlyList<Finding>? findings = null, string? duetChat = null) =>
        AssistantWakes.Plan(watch, new TaskBoard(tasks.ToArray()), permissions ?? [], findings ?? [], now, duetChat);

    [Fact]
    public void The_first_look_seeds_silently()
    {
        var plan = Plan(null, [Asking("Which first?")], At);

        var nothing = Assert.IsType<AssistantWake.Nothing>(plan);
        Assert.Single(nothing.Store.Value.Seen);
        Assert.Null(nothing.Store.Value.LastWake);
    }

    [Fact]
    public void A_new_question_wakes_and_is_seen_after()
    {
        var old = Asking("old");
        var seed = ((AssistantWake.Nothing)Plan(null, [old], At)).Store.Value;
        var fresh = Asking("Which clinic first?", "Clinics");

        var wake = Assert.IsType<AssistantWake.Wake>(Plan(seed, [old, fresh], At.AddMinutes(1)));

        Assert.Contains("Clinics", wake.Message);
        Assert.Contains("asks a question", wake.Message);
        Assert.StartsWith(ManagerWakes.Prefix, wake.Message);
        Assert.Equal(At.AddMinutes(1), wake.After.LastWake);
        Assert.IsType<AssistantWake.Nothing>(Plan(wake.After, [old, fresh], At.AddHours(2)));
    }

    // Deskbar-reports #174 and #175: the wake names the address the user set, and with none set says to send nothing, so an
    // assistant that started before the setting changed does not go by its older briefing.
    [Fact]
    public void A_wake_names_the_Duet_address_or_says_to_send_nothing()
    {
        var seed = ((AssistantWake.Nothing)Plan(null, [], At)).Store.Value;

        var set = Assert.IsType<AssistantWake.Wake>(Plan(seed, [Asking("one")], At, duetChat: "session_01Duet")).Message;
        var unset = Assert.IsType<AssistantWake.Wake>(Plan(seed, [Asking("one")], At)).Message;

        Assert.Contains("SendMessage to session_01Duet, the address they set", set);
        Assert.Contains("Send nothing to the user's Claude Duet chat", unset);
        Assert.DoesNotContain("SendMessage", unset);
    }

    [Fact]
    public void Wakes_are_batched_by_the_gap()
    {
        var first = Asking("one");
        var seed = ((AssistantWake.Nothing)Plan(null, [], At)).Store.Value;
        var woken = ((AssistantWake.Wake)Plan(seed, [first], At)).After;
        var second = Asking("two");

        Assert.IsType<AssistantWake.Nothing>(Plan(woken, [first, second], At + AssistantWakes.MinGap - TimeSpan.FromMinutes(1)));
        Assert.IsType<AssistantWake.Wake>(Plan(woken, [first, second], At + AssistantWakes.MinGap));
    }

    [Fact]
    public void The_same_words_asked_again_are_not_news()
    {
        var task = Asking("Merge it?");
        var seed = ((AssistantWake.Nothing)Plan(null, [task], At)).Store.Value;
        var setAside = task with { Question = Maybe<string>.None };

        // Set aside (the key absent for a while), then the same words back: no wake.
        var whileAside = Plan(seed, [setAside], At.AddHours(1));
        var kept = ((AssistantWake.Nothing)whileAside).Store.GetValueOrDefault(seed);
        Assert.IsType<AssistantWake.Nothing>(Plan(kept, [task], At.AddHours(2)));
    }

    [Fact]
    public void A_question_turning_into_a_merge_ask_wakes_once_more()
    {
        var task = Asking("Which way?");
        var seed = ((AssistantWake.Nothing)Plan(null, [task], At)).Store.Value;

        Assert.IsType<AssistantWake.Wake>(Plan(seed, [task with { Question = "Merge [PR 5](https://github.com/o/r/pull/5): CI is green" }], At.AddHours(1)));
    }

    [Fact]
    public void A_hand_back_and_a_permission_wake()
    {
        var quiet = Task("Quiet") with { HandedBack = At };
        var permission = Task("Perm");
        var seed = ((AssistantWake.Nothing)Plan(null, [], At)).Store.Value;

        var wake = Assert.IsType<AssistantWake.Wake>(Plan(seed, [quiet, permission], At.AddMinutes(1), permissions: [permission.Id]));

        Assert.Contains("went quiet", wake.Message);
        Assert.Contains("asks for a permission", wake.Message);
    }

    [Fact]
    public void A_stall_finding_wakes_but_a_repository_finding_does_not()
    {
        var stuck = Task("Stuck one");
        var seed = ((AssistantWake.Nothing)Plan(null, [stuck], At)).Store.Value;

        Assert.IsType<AssistantWake.Nothing>(Plan(seed, [stuck], At.AddMinutes(1),
            findings: [new Finding(FindingKind.RedMainUntaken, Maybe<Guid>.None, "o/r main has been red")]));
        Assert.IsType<AssistantWake.Wake>(Plan(seed, [stuck], At.AddMinutes(1),
            findings: [new Finding(FindingKind.Stuck, stuck.Id, "stuck for 3 hours")]));
    }

    [Fact]
    public void Snoozed_tasks_wake_nothing()
    {
        var seed = ((AssistantWake.Nothing)Plan(null, [], At)).Store.Value;
        var snoozed = Asking("later?") with { SnoozedUntil = At.AddDays(1) };

        Assert.IsType<AssistantWake.Nothing>(Plan(seed, [snoozed], At.AddMinutes(1)));
    }

    [Fact]
    public void A_question_back_from_a_snooze_is_not_news()
    {
        var task = Asking("Which first?");
        var seed = ((AssistantWake.Nothing)Plan(null, [task], At)).Store.Value;
        var whileSnoozed = ((AssistantWake.Nothing)Plan(seed, [task with { SnoozedUntil = At.AddHours(3) }], At.AddHours(1))).Store.GetValueOrDefault(seed);

        Assert.IsType<AssistantWake.Nothing>(Plan(whileSnoozed, [task], At.AddHours(4)));
    }

    [Fact]
    public void A_task_handed_back_twice_in_a_day_wakes_once()
    {
        var task = Task("Quiet");
        var seed = ((AssistantWake.Nothing)Plan(null, [], At)).Store.Value;
        var woken = ((AssistantWake.Wake)Plan(seed, [task with { HandedBack = At }], At)).After;

        // Nudged, it ran, went quiet again an hour later: the same day's key, no second wake (no nudge loop).
        Assert.IsType<AssistantWake.Nothing>(Plan(woken, [task with { HandedBack = At.AddHours(1) }], At.AddHours(1)));
    }

    [Fact]
    public void A_closed_tasks_keys_are_pruned()
    {
        var task = Asking("done?");
        var seed = ((AssistantWake.Nothing)Plan(null, [task], At)).Store.Value;

        var pruned = Assert.IsType<AssistantWake.Nothing>(Plan(seed, [], At.AddMinutes(1)));

        Assert.Empty(pruned.Store.Value.Seen);
    }

    // Slow workflow runs belong to no task, so the repository is the news: once a day, however often it is found.
    [Fact]
    public void Slow_runs_wake_once_a_day()
    {
        Finding Waits(DateTimeOffset since, string line = "acme/shop 3 jobs waited") => new(FindingKind.RunnerWait, Maybe<Guid>.None, line) { Since = since };
        var seed = ((AssistantWake.Nothing)Plan(null, [Task()], At)).Store.Value;

        var wake = Assert.IsType<AssistantWake.Wake>(Plan(seed, [Task()], At, findings: [Waits(At)]));
        Assert.Contains("- acme/shop 3 jobs waited", wake.Message);
        Assert.Contains(TaskInspection.RunAdvice, wake.Message);

        Assert.IsType<AssistantWake.Nothing>(Plan(wake.After, [Task()], At.AddHours(1), findings: [Waits(At.AddHours(1), "acme/shop 9 jobs waited")]));
        Assert.IsType<AssistantWake.Wake>(Plan(wake.After, [Task()], At.AddDays(7), findings: [Waits(At.AddDays(7))]));

        // The repository moved to another project the same day: its assistant is not told again.
        Assert.Empty(AssistantWakes.NotReportedBy([wake.After], [Waits(At.AddHours(1))]));
        Assert.Single(AssistantWakes.NotReportedBy([seed], [Waits(At)]));
    }

    [Fact]
    public void Route_gives_each_project_its_tasks_and_repositories()
    {
        var other = Guid.NewGuid();
        var mine = Task("Mine") with { PullRequests = [new PullRequestLink("Acme", "shop", 7)] };
        var theirs = Task("Theirs") with { WorkspaceId = Maybe.From(other) };
        var board = new TaskBoard([mine, theirs]);
        var project = new TaskProject(Guid.NewGuid(), "P", [Workspace]);
        var findings = new[]
        {
            new Finding(FindingKind.Stuck, mine.Id, "mine"),
            new Finding(FindingKind.Stuck, theirs.Id, "theirs"),
            new Finding(FindingKind.RedMainUntaken, Maybe<Guid>.None, "acme/shop main has been red"),
            new Finding(FindingKind.UnassignedClaude, Maybe<Guid>.None, "https://github.com/other/repo/issues/3 \"x\""),
        };

        var routed = TaskInspection.Route(findings, board, project);

        Assert.Equal(["mine", "acme/shop main has been red"], routed.Select(f => f.Line));
    }

    [Fact]
    public void An_assistants_window_title_carries_its_projects_short_id()
    {
        var id = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
        var title = ManagerSession.AssistantWindowTitle("Gepha", id);

        Assert.Equal("Deskbar Gepha assistant 0f8fad5b", ManagerSession.AssistantName("Gepha", id));
        Assert.Equal(Maybe.From("0f8fad5b"), ManagerSession.AssistantMarkOf(title));
        Assert.Equal(Maybe<string>.None, ManagerSession.AssistantMarkOf(ManagerSession.WindowTitle));
        Assert.Equal(Maybe<string>.None, ManagerSession.AssistantMarkOf("Fix the bar · 8d3cb8a2 · Claude"));
    }

    [Fact]
    public void A_long_project_name_keeps_the_short_id_in_the_window_title()
    {
        var id = Guid.NewGuid();
        var title = ManagerSession.AssistantWindowTitle(new string('x', 120), id);

        Assert.Equal(Maybe.From(id.ToString()[..8]), ManagerSession.AssistantMarkOf(title));
    }

    [Fact]
    public void An_assistants_briefing_names_its_project_and_duties_within_the_cap()
    {
        var briefing = ManagerSession.Briefing("C:/s/deskbar.cmd", "Gepha");
        var lines = briefing.Split('\n');

        Assert.True(lines.Length < 40, $"{lines.Length} lines");
        Assert.Contains("assistant for the project Gepha", briefing);
        Assert.Contains("task project-next -", briefing);
        Assert.Contains("gh issue create", briefing);
        Assert.Contains("<!-- deskbar:business -->", briefing);
        Assert.Contains("your project's tasks only", briefing);
        Assert.DoesNotContain("handed-back task not marked AGAIN", briefing);
    }

    [Fact]
    public void An_assistant_starts_under_its_own_name_and_may_file_an_issue()
    {
        var args = ManagerSession.StartArguments("C:/b.md", "C:/s/deskbar.cmd", name: "Deskbar Gepha assistant 0f8fad5b");

        Assert.Equal("Deskbar Gepha assistant 0f8fad5b", args[args.ToList().IndexOf("-n") + 1]);
        Assert.Equal("Deskbar Gepha assistant 0f8fad5b", args[args.ToList().IndexOf("--remote-control") + 1]);
        Assert.Contains("Bash(gh issue create:*)", args);
    }
}
