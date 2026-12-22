using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Task fa22a198: three tasks still asked "Update Deskbar to v2.6.77" after the user had installed it, because the answer
// that filled their ticks (TaskService.Arrived) settled nothing and told no session. The running build now settles such a
// question and wakes the session (RunningQuestions). Driven through TaskService, the way the running-change watch drives
// it: the question is asked, the build is heard of, then GitHub's answers land.
public sealed class RunningQuestionsTests
{
    DateTimeOffset clock = new(2026, 11, 27, 21, 45, 0, TimeSpan.Zero);
    readonly MemoryStore store = new();
    readonly Guid ws = Guid.NewGuid();

    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.77", "7eadd69079");
    static readonly PullRequestLink Pr697 = new("AppifySheets", "Deskbar", 697);
    static readonly PullRequestLink Pr698 = new("AppifySheets", "Deskbar", 698);
    static readonly PullRequestLink Portal = new("AppifySheets", "portal", 301);

    static readonly PullRequestArrival Running = new(PullRequestState.Merged, true);
    static readonly PullRequestArrival MergedNotHere = new(PullRequestState.Merged, false);

    const string Update =
        "Update Deskbar to [v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) (tray menu, Check for updates): it carries [Deskbar #697](https://github.com/AppifySheets/Deskbar/pull/697). You are still on 2.6.76.";

    static TaskSession Session(string id, DateTimeOffset at) => new(id, @"C:\repos\TaskSpaces", at, Maybe<DateTimeOffset>.None);

    static Dictionary<string, PullRequestArrival> Facts(params (PullRequestLink Link, PullRequestArrival Arrival)[] facts) =>
        facts.ToDictionary(f => f.Link.Key, f => f.Arrival);

    // A task with the pull requests recorded, waiting on the question, the service, and the nudges it sends.
    (TaskService Service, Guid Id, List<WatchNudge> Nudges) Waiting(string question, bool deploy, IReadOnlyList<string>? options,
        params PullRequestLink[] links)
    {
        var s = new TaskService(store, () => clock);
        var id = s.Create("that hover text seems redundant", ws, Session("f5d44c39", clock)).Value.Id;
        links.ToList().ForEach(l => s.AddPullRequest(id, l));
        Assert.True(s.Ask(id, question, options: options, deploy: deploy).IsSuccess);
        var nudges = new List<WatchNudge>();
        s.WatchNudges.Subscribe(nudges.Add);
        return (s, id, nudges);
    }

    // The update is installed overnight: Deskbar restarts into the new build, hears of it, then GitHub answers.
    void Updated(TaskService s, Dictionary<string, PullRequestArrival> facts)
    {
        clock = clock.AddHours(7.5);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        clock = clock.AddSeconds(30);
        s.Arrived(Build, facts);
    }

    TaskItem Task(TaskService s, Guid id) => s.Board.Tasks.Single(t => t.Id == id);

    [Fact]
    public void A_deploy_hand_over_is_settled_once_the_running_build_carries_the_change()
    {
        var (s, id, nudges) = Waiting(Update, deploy: true, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        var task = Task(s, id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.False(task.Question.HasValue);
        Assert.Equal("Question settled: this Deskbar runs 2.6.77, which carries [Deskbar PR #697](https://github.com/AppifySheets/Deskbar/pull/697).",
            task.Comments.Last().Markdown);
        var nudge = Assert.Single(nudges);
        Assert.Equal(id, nudge.TaskId);
        Assert.Contains("the running Deskbar is now 2.6.77+7eadd69079, which carries Deskbar PR #697 (https://github.com/AppifySheets/Deskbar/pull/697)", nudge.Text);
        Assert.Contains("task deployed", nudge.Text);
    }

    // 6da6758f asked the same without --deploy, and with no PR link at all: an instruction with no "?" counts too.
    [Fact]
    public void A_plain_update_instruction_is_settled_too()
    {
        var (s, id, nudges) = Waiting(
            "Update Deskbar to [v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) (tray menu, Update): it puts a short chat back at the bottom. Your running copy is still 2.6.76.",
            deploy: false, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.InProgress, Task(s, id).Status);
        Assert.Single(nudges);
    }

    [Fact]
    public void A_change_not_in_this_build_settles_nothing()
    {
        var (s, id, nudges) = Waiting(Update, deploy: true, options: null, Pr697);

        Updated(s, Facts((Pr697, MergedNotHere)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // A question asked while this build already ran the change is about something else: it is left for the user.
    [Fact]
    public void A_question_asked_after_this_build_started_is_left_alone()
    {
        var s = new TaskService(store, () => clock);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        clock = clock.AddMinutes(5);
        var id = s.Create("Chip", ws, Session("s1", clock)).Value.Id;
        s.AddPullRequest(id, Pr697);
        Assert.True(s.Ask(id, "Look at the new chip on the bar and tell me", deploy: false).IsSuccess);

        clock = clock.AddSeconds(30);
        s.Arrived(Build, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // Task 23b1f7de: the session read 2.6.157, Deskbar updated itself to 2.6.158 (GitHub's answers about the build in within
    // seconds), and the hand-over naming 2.6.158 landed 24 seconds after the start. It asks for the install this Deskbar
    // already runs, so it is settled at the ask itself: no later answer would change and look at it again.
    const string Handover =
        "Install [Deskbar v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) from the tray's update item: it carries [Deskbar #697](https://github.com/AppifySheets/Deskbar/pull/697). The running app is still 2.6.76.";

    // The build started and GitHub has answered; the task, its pull request and its session are in place for the ask.
    (TaskService Service, Guid Id, List<WatchNudge> Nudges) RunningAlready()
    {
        var s = new TaskService(store, () => clock);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        clock = clock.AddSeconds(5);
        var id = s.Create("Comment before start", ws, Session("s1", clock)).Value.Id;
        s.AddPullRequest(id, Pr697);
        s.Arrived(Build, Facts((Pr697, Running)));
        clock = clock.AddSeconds(19);
        var nudges = new List<WatchNudge>();
        s.WatchNudges.Subscribe(nudges.Add);
        return (s, id, nudges);
    }

    [Fact]
    public void A_hand_over_naming_the_running_version_is_settled_when_it_is_asked()
    {
        var (s, id, nudges) = RunningAlready();

        Assert.True(s.Ask(id, Handover, deploy: true).IsSuccess);

        var task = Task(s, id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.False(task.Question.HasValue);
        Assert.StartsWith("Question settled: this Deskbar runs 2.6.77", task.Comments.Last().Markdown);
        Assert.Contains("task deployed", Assert.Single(nudges).Text);
    }

    // The same race with GitHub's answer landing after the ask: the answer settles it, though the ask is younger than the build.
    [Fact]
    public void A_hand_over_naming_the_running_version_is_settled_when_the_answer_lands_after_it()
    {
        var s = new TaskService(store, () => clock);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        clock = clock.AddSeconds(24);
        var id = s.Create("Comment before start", ws, Session("s1", clock)).Value.Id;
        s.AddPullRequest(id, Pr697);
        Assert.True(s.Ask(id, Handover, deploy: true).IsSuccess);
        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);

        clock = clock.AddSeconds(10);
        s.Arrived(Build, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.InProgress, Task(s, id).Status);
    }

    // Only the marked hand-over is read as the install: the same words asked without --deploy could be a "try it in
    // 2.6.77" instruction, which the running version does not answer.
    [Fact]
    public void An_unmarked_question_naming_the_running_version_is_left_alone_when_asked_after_the_start()
    {
        var (s, id, nudges) = RunningAlready();

        Assert.True(s.Ask(id, Handover, deploy: false).IsSuccess);

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // Review finding: a hand-over asked after the start that names a version other than this build's is about another
    // install (a lower number is not "reached" in any useful sense), and one that also asks something waits for an answer.
    [Theory]
    [InlineData("Update Claude Code to 2.1.40 on this machine, the new hook needs it")]
    [InlineData("Install [Deskbar v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) from the tray, then does the chip turn violet?")]
    public void A_hand_over_asked_after_the_start_that_is_not_just_this_install_is_left_alone(string question)
    {
        var (s, id, nudges) = RunningAlready();

        Assert.True(s.Ask(id, question, deploy: true).IsSuccess);

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // Deskbar-reports #97: task 86c23055's session knew this PC already ran 2.6.231 and asked for the same version's install
    // on another machine. It names no older build it read, so it is no race with the update, and this PC's version says
    // nothing about that machine.
    [Fact]
    public void A_hand_over_for_an_install_on_another_machine_is_left_alone()
    {
        var (s, id, nudges) = RunningAlready();

        Assert.True(s.Ask(id,
            "Install [Deskbar v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) on the Windows 10 PC over RDP, then turn the server on and pair it with this PC. Tell me here once it is paired.",
            deploy: true).IsSuccess);

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // Review finding: the hand-over names the other machine's old version. That is not the build the session read here,
    // so it is no race either, and a lower number of another program (Claude Code 2.1.40) is not one.
    [Theory]
    [InlineData("Install [Deskbar v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) on the Windows 10 PC over RDP; it still runs 2.6.70 there.")]
    [InlineData("Install [Deskbar v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) on the server, it needs Claude Code 2.1.40 too.")]
    public void A_hand_over_naming_another_machines_old_version_is_left_alone(string question)
    {
        var (s, id, nudges) = RunningAlready();

        Assert.True(s.Ask(id, question, deploy: true).IsSuccess);

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // The race lasts as long as a session takes to read the version and ask: a hand-over asked long after the start is
    // not one, even if it names an older build (it may be another machine's).
    [Fact]
    public void A_hand_over_asked_long_after_the_start_is_left_alone()
    {
        var (s, id, nudges) = RunningAlready();
        clock = clock.AddMinutes(30);

        Assert.True(s.Ask(id, Handover, deploy: true).IsSuccess);

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // A hand-over naming no version may be about another deploy ("redeploy the site"): the age rule still guards it.
    [Fact]
    public void A_hand_over_naming_no_version_is_left_alone_when_asked_after_the_start()
    {
        var (s, id, nudges) = RunningAlready();

        Assert.True(s.Ask(id, "Redeploy the site from the hosting panel", deploy: true).IsSuccess);

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // Review finding: a reboot, a crash or a later update restarts Deskbar too, so a plain instruction asked while the
    // change already ran must not read the restart as the install it asked for. It names no version, so it waits.
    [Fact]
    public void A_restart_does_not_settle_an_instruction_that_names_no_version()
    {
        var (s, id, nudges) = Waiting("Look at the new chip on the bar and tell me", deploy: false, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // The question asks for a version this build has not reached: it waits, even with the change inside.
    [Fact]
    public void A_version_newer_than_this_build_settles_nothing()
    {
        var (s, id, _) = Waiting(
            "Update Deskbar to [v2.6.78](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.78) (tray menu, Update). You run 2.6.77.",
            deploy: true, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // A deploy hand-over that names no version is still the update ask.
    [Fact]
    public void A_deploy_hand_over_without_a_version_is_settled()
    {
        var (s, id, _) = Waiting("Install the Deskbar update from the tray menu (Check for updates)", deploy: true, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.InProgress, Task(s, id).Status);
    }

    [Theory]
    [InlineData("Update Deskbar to v2.6.77. You are still on 2.6.76.", "2.6.77")]
    [InlineData("[Deskbar 2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77)", "2.6.77")]
    [InlineData("Reach it at 10.0.0.12 after the update", "")]
    [InlineData("Nothing versioned here", "")]
    // Task f1ebd415: a version written as a build (number plus commit) says what runs, not what to install.
    [InlineData("Install [v2.6.86](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.86). The Deskbar running now is a test build (2.6.441+6b7d601).", "2.6.86")]
    [InlineData("Install 2.6.86 from the tray. Running now: 2.6.441+6b7d601.", "2.6.86")]
    // Naming only builds keeps the old reading, so the hand-over still waits for that number.
    [InlineData("Try the test build 2.6.441+6b7d601", "2.6.441")]
    // "+dev" is not a commit.
    [InlineData("Install 2.6.86+dev, you run 2.6.80", "2.6.86")]
    // Still the highest of the rest, not a linked release (review finding): an old release linked as context, or the
    // running version linked, must not decide.
    [InlineData("Broken since [v2.6.50](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.50). Install v2.6.80 from the tray.", "2.6.80")]
    [InlineData("You run [v2.6.158](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.158). Install 2.6.160 from the tray.", "2.6.160")]
    public void The_version_a_question_asks_for_is_read(string text, string expected) =>
        Assert.Equal(expected, RunningQuestions.AskedVersion(text).Map(v => v.ToString()).GetValueOrDefault(""));

    // Task f1ebd415 (71aae045 on 11-28): the hand-over named the running test build 2.6.441, above every release, and
    // waited for it for a week after the linked release was installed.
    [Fact]
    public void A_hand_over_that_mentions_a_higher_running_test_build_is_settled_by_the_linked_release()
    {
        var (s, id, _) = Waiting(
            "Install [v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77), which has the change. The Deskbar running now is a test build from another worktree (2.6.441+6b7d601). It predates the change and outranks every release.",
            deploy: true, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.InProgress, Task(s, id).Status);
    }

    [Fact]
    public void A_question_that_asks_something_is_left_alone()
    {
        var (s, id, _) = Waiting("Should the chip be amber or grey?", deploy: false, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // Deskbar-reports #28: a question that named the running version only to say the fixes were in, then asked the user to
    // close reports and answer two yes-or-no decisions, was settled once the build carried the task's pull requests. It
    // names a version this build has reached and links no pull request, so only its "?" tells it is a decision.
    [Fact]
    public void A_question_that_names_a_running_version_but_asks_for_decisions_is_left_alone()
    {
        var (s, id, _) = Waiting("Close the nine fixed reports, then answer two decisions. All the fixes run in your 2.6.76.\n\n"
            + "1. Close a task's own window when it is marked finished: build it, yes or no?\n2. A mockup first, yes or no?",
            deploy: false, options: null, Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    [Fact]
    public void A_question_with_answer_buttons_is_left_alone()
    {
        var (s, id, _) = Waiting("Pick a colour for the chip", deploy: false, options: ["Amber", "Grey"], Pr697);

        Updated(s, Facts((Pr697, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // Deskbar-reports #50: the settled line named a pull request that was closed without a merge.
    [Fact]
    public void The_settled_line_names_only_the_pull_requests_the_running_build_carries()
    {
        var (s, _, _) = Waiting(Update, deploy: true, options: null, Pr697, Pr698);
        var facts = Facts((Pr697, Running), (Pr698, new PullRequestArrival(PullRequestState.Closed, false)));

        var settled = Assert.Single(RunningQuestions.Settlements(s.Board, Build, facts, clock.AddHours(1)));

        Assert.Contains("/pull/697", settled.Note);
        Assert.DoesNotContain("/pull/698", settled.Note);
        Assert.DoesNotContain("/pull/698", settled.Wake);
    }

    // "Merge #698 next" is about #698, which the task does not record: its own watch settles it, not the running build.
    [Fact]
    public void A_question_linking_a_pull_request_the_task_does_not_record_is_left_alone()
    {
        var (s, id, _) = Waiting("Merge [Deskbar #698](https://github.com/AppifySheets/Deskbar/pull/698) next", deploy: false, options: null, Pr697);

        Updated(s, Facts((Pr697, Running), (Pr698, Running)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // Deskbar-reports #98: task df176d67 recorded Deskbar #1053 and a colleague's stock #730, asked only for the Deskbar
    // install, and still waited four days after a newer Deskbar ran, since nobody reports stock #730 deployed. A question
    // that asks for Deskbar's release by name is answered once Deskbar's part runs; the session hears the rest is not
    // reported deployed, so it does not report it on the strength of Deskbar's version.
    [Fact]
    public void A_deskbar_install_on_a_task_that_also_changed_another_app_is_settled()
    {
        var (s, id, nudges) = Waiting(
            "Install Deskbar [v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77) (tray, Check for updates). It has the fix; the running copy is 2.6.76.",
            deploy: true, options: null, Pr697, Portal);

        Updated(s, Facts((Pr697, Running), (Portal, MergedNotHere)));

        Assert.Equal(TaskStatus.InProgress, Task(s, id).Status);
        var text = Assert.Single(nudges).Text;
        Assert.Contains("That is Deskbar's part only: portal PR #301 (https://github.com/AppifySheets/portal/pull/301) is not reported deployed.", text);
        Assert.DoesNotContain("That is the deploy", text);
    }

    // The same with "Deskbar 2.6.77" written out and no release link: the name before the version says which install.
    [Fact]
    public void A_deskbar_install_named_without_a_link_is_settled_on_a_task_that_also_changed_another_app()
    {
        var (s, id, _) = Waiting("Update Deskbar 2.6.77 from the tray. You run 2.6.76.", deploy: true, options: null, Pr697, Portal);

        Updated(s, Facts((Pr697, Running), (Portal, MergedNotHere)));

        Assert.Equal(TaskStatus.InProgress, Task(s, id).Status);
    }

    // A question that also asks for the other app's deploy, or names no Deskbar release at all, is about that deploy too,
    // which Deskbar's own version says nothing about.
    [Theory]
    [InlineData("Update Deskbar to [v2.6.77](https://github.com/AppifySheets/Deskbar/releases/tag/v2.6.77), then redeploy the portal.")]
    [InlineData("Redeploy the portal from its pipeline.")]
    [InlineData("Install 2.6.77 from the tray.")]
    // Review finding: a Deskbar version named only as context, beside the other app's deploy.
    [InlineData("Redeploy the site from its pipeline, I can't reach it. You're on Deskbar 2.6.76 already, nothing to do there.")]
    [InlineData("Deploy the API, then install Deskbar 2.6.77 from the tray.")]
    public void A_question_about_the_other_apps_deploy_is_left_alone(string question)
    {
        var (s, id, nudges) = Waiting(question, deploy: true, options: null, Pr697, Portal);

        Updated(s, Facts((Pr697, Running), (Portal, MergedNotHere)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
        Assert.Empty(nudges);
    }

    // The other app's pull request still open: the change does not run as a whole and nothing says it merged.
    [Fact]
    public void A_deskbar_install_waits_while_the_other_apps_pull_request_is_open()
    {
        var (s, id, _) = Waiting(Update, deploy: true, options: null, Pr697, Portal);

        Updated(s, Facts((Pr697, Running), (Portal, new PullRequestArrival(PullRequestState.Open, false))));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // A Deskbar install is not settled while Deskbar's own part does not run, whatever the other app does.
    [Fact]
    public void A_deskbar_install_waits_for_deskbars_own_part_on_a_task_that_also_changed_another_app()
    {
        var (s, id, _) = Waiting(Update, deploy: true, options: null, Pr697, Pr698, Portal);

        Updated(s, Facts((Pr697, Running), (Pr698, MergedNotHere), (Portal, MergedNotHere)));

        Assert.Equal(TaskStatus.WaitingOnYou, Task(s, id).Status);
    }

    // Every look hands the whole set over again: a question settled once is not settled, noted or nudged twice.
    [Fact]
    public void A_settled_question_is_told_once()
    {
        var (s, id, nudges) = Waiting(Update, deploy: true, options: null, Pr697, Pr698);

        Updated(s, Facts((Pr697, Running), (Pr698, Running)));
        s.Arrived(Build, Facts((Pr697, Running), (Pr698, Running), (Portal, MergedNotHere)));

        Assert.Single(nudges);
        Assert.Contains("carries [Deskbar PR #697](https://github.com/AppifySheets/Deskbar/pull/697) and [Deskbar PR #698](https://github.com/AppifySheets/Deskbar/pull/698).",
            Task(s, id).Comments.Last().Markdown);
    }

    // A store that keeps the board in memory, as TaskServiceTests' does.
    sealed class MemoryStore : ITaskStore
    {
        TaskBoard stored = TaskBoard.Empty;

        public Result<TaskBoard> Load() => stored;

        public Result Save(TaskBoard board)
        {
            stored = board;
            return Result.Success();
        }
    }
}
