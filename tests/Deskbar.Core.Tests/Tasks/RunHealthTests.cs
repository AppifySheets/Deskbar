using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// SLOW, WAITING AND PILED-UP WORKFLOW RUNS (Deskbar tasks a4dc53da and 08f94ea2, RunHealth). The numbers are those of
// 2026-12-22, the day the checks were asked for: waits of 341, 392 and 280 seconds against a usual 18, a Test step of 945
// seconds against a usual 420, and 14 Builds on main at once.
public sealed class RunHealthTests
{
    const string Repo = "acme/shop";
    static readonly DateTimeOffset Now = new(2026, 12, 22, 19, 10, 0, TimeSpan.Zero);

    static WorkflowRun Run(long id, DateTimeOffset started, int seconds = 600, string name = "Build", string branch = "main", string conclusion = "success") =>
        new(id, 1, name, branch, conclusion.Length > 0, conclusion, started, started.AddSeconds(seconds), $"https://github.com/{Repo}/actions/runs/{id}");

    // A job that waited `wait` seconds for its runner, with one Test step of `test` seconds that ended green.
    static RunJob Job(DateTimeOffset created, int wait, int test = 420, string name = "tests / Tests (L6.2)", string conclusion = "success") =>
        new(name, false, created, created.AddSeconds(wait),
            [new RunStep("Test", conclusion, created.AddSeconds(wait), created.AddSeconds(wait + test))]);

    // Ten usual runs, the day before: an hour apart, each waiting 18 seconds and testing for 420.
    static IReadOnlyList<RunWithJobs> Usual() =>
        Enumerable.Range(1, 10).Select(i => (Id: i, At: Now.AddDays(-1).AddHours(-i)))
            .Select(x => new RunWithJobs(Run(x.Id, x.At), [Job(x.At, 18)])).ToList();

    static IReadOnlyList<Finding> Find(params RunWithJobs[] runs) =>
        RunHealth.Find(new RunSnapshot(Now, [new RepositoryRuns(Repo, [.. runs, .. Usual()])]));

    [Fact]
    public void UsualRunsAreNoFinding() => Assert.Empty(Find(new RunWithJobs(Run(100, Now.AddMinutes(-30)), [Job(Now.AddMinutes(-30), 18)])));

    // --- waits --------------------------------------------------------------------------------------------------------

    [Fact]
    public void ThreeLongWaitsAreOneFindingWithTheWorstAndTheUsual()
    {
        var at = Now.AddMinutes(-42);
        var finding = Assert.Single(Find(new RunWithJobs(Run(100, at), [Job(at, 341, 20), Job(at, 392), Job(at, 280, 5)])));
        Assert.Equal(FindingKind.RunnerWait, finding.Kind);
        Assert.StartsWith($"{Repo} 3 jobs waited 4 min or longer", finding.Line);
        Assert.Contains("the longest 6 min 32 s (usually 18 s): https://github.com/acme/shop/actions/runs/100", finding.Line);
        Assert.Equal(at.AddSeconds(392), finding.Since.Value);
    }

    // One long wait is how a job held by its own concurrency group looks afterwards.
    [Fact]
    public void OneLongWaitIsNot() =>
        Assert.Empty(Find(new RunWithJobs(Run(100, Now.AddMinutes(-42)), [Job(Now.AddMinutes(-42), 392)])));

    [Fact]
    public void WaitsLongAgoAreNot()
    {
        var at = Now.AddHours(-5);
        Assert.Empty(Find(new RunWithJobs(Run(100, at), [Job(at, 341), Job(at, 392), Job(at, 280)])));
    }

    // A job still in the queue waits until now; one GitHub left "queued" for days is a ghost.
    [Fact]
    public void JobsStillInTheQueueCountUntilNowAndGhostsDoNot()
    {
        RunJob Queued(DateTimeOffset at) => new("Changes", true, at, Maybe<DateTimeOffset>.None, []);
        var finding = Assert.Single(Find(new RunWithJobs(Run(100, Now.AddMinutes(-52), conclusion: ""), [.. Enumerable.Repeat(Queued(Now.AddMinutes(-52)), 3)])));
        Assert.Contains("3 of them still waiting, the longest 52 min", finding.Line);
        Assert.Empty(Find(new RunWithJobs(Run(100, Now.AddDays(-15), conclusion: ""), [.. Enumerable.Repeat(Queued(Now.AddDays(-15)), 3)])));
    }

    // Deskbar started in the middle of an outage and has read little else: the waits are reported, without a usual to show.
    [Fact]
    public void AnOutageWithNoOtherHistoryIsStillReported()
    {
        RunWithJobs At(long id, DateTimeOffset at) => new(Run(id, at, branch: $"b{id}"), [Job(at, 400), Job(at, 400), Job(at, 400)]);
        var finding = Assert.Single(RunHealth.Find(new RunSnapshot(Now, [new RepositoryRuns(Repo, [At(100, Now.AddHours(-1)), .. Enumerable.Range(1, 5).Select(i => At(i, Now.AddHours(-3).AddMinutes(-i)))])])));
        Assert.Equal(FindingKind.RunnerWait, finding.Kind);
        Assert.DoesNotContain("usually", finding.Line);
    }

    // The evening of 2026-12-22: most of the hundred runs GitHub lists are from the outage itself, and their long waits
    // must not become the usual one.
    [Fact]
    public void AnOutageDoesNotBecomeUsual()
    {
        var outage = Enumerable.Range(0, 20).Select(i => (Id: 200L + i, At: Now.AddHours(-3).AddMinutes(-i)))
            .Select(x => new RunWithJobs(Run(x.Id, x.At, branch: $"b{x.Id}"), [Job(x.At, 2000)]));
        var at = Now.AddMinutes(-42);
        var finding = Assert.Single(Find([new RunWithJobs(Run(100, at), [Job(at, 341), Job(at, 392), Job(at, 280)]), .. outage]));
        Assert.Contains("(usually 18 s)", finding.Line);
    }

    // --- slow steps ---------------------------------------------------------------------------------------------------

    // The brackets name what the run selected; the step is the same one.
    [Fact]
    public void AStepAtTwiceItsUsualTimeIsSlow()
    {
        var at = Now.AddMinutes(-30);
        var finding = Assert.Single(Find(new RunWithJobs(Run(100, at), [Job(at, 18, 945, "tests / Tests (L2.3, L3.1, L5.1, L6.2)")])));
        Assert.Equal(FindingKind.SlowStep, finding.Kind);
        Assert.StartsWith($"{Repo} slow steps", finding.Line);
        Assert.Contains("\"Test\" of Build, tests / Tests, took 15 min 45 s (usually 7 min)", finding.Line);
    }

    [Fact]
    public void AStepSomewhatOverItsUsualTimeIsNot() =>
        Assert.Empty(Find(new RunWithJobs(Run(100, Now.AddMinutes(-30)), [Job(Now.AddMinutes(-30), 18, 677)])));

    [Fact]
    public void AStepStillRunningCountsForAsLongAsItHasRun()
    {
        var at = Now.AddMinutes(-31);
        var finding = Assert.Single(Find(new RunWithJobs(Run(100, at, conclusion: ""),
            [new RunJob("tests / Tests", false, at, at.AddSeconds(18), [new RunStep("Test", "", at.AddMinutes(1), Maybe<DateTimeOffset>.None)])])));
        Assert.Contains("is still running after 30 min (usually 7 min)", finding.Line);
    }

    // GitHub names a matrix's jobs in brackets too: each is measured against its own past once it has one.
    [Fact]
    public void AMatrixJobIsMeasuredAgainstItself()
    {
        var past = Enumerable.Range(1, 8).Select(i => (Id: 300L + i, At: Now.AddDays(-2).AddHours(-i)))
            .Select(x => new RunWithJobs(Run(x.Id, x.At, name: "CI"), [Job(x.At, 18, 800, "tests (0 of 2)"), Job(x.At, 18, 200, "tests (1 of 2)"), Job(x.At, 18, 200, "tests (1 of 2)")]));
        RunWithJobs Today(string job) => new(Run(100, Now.AddMinutes(-30), name: "CI"), [Job(Now.AddMinutes(-30), 18, 820, job)]);
        Assert.Empty(Find([Today("tests (0 of 2)"), .. past]));
        Assert.Single(Find([Today("tests (1 of 2)"), .. past]));
    }

    // With too little history nothing is usual, and nothing slow.
    [Fact]
    public void AStepWithoutHistoryIsNot() =>
        Assert.Empty(RunHealth.Find(new RunSnapshot(Now, [new RepositoryRuns(Repo, [new RunWithJobs(Run(100, Now.AddHours(-1)), [Job(Now.AddHours(-1), 18, 3000)]), .. Usual().Take(4)])])));

    // --- pile-ups -----------------------------------------------------------------------------------------------------

    static RunWithJobs[] Burst(int runs, string conclusion = "success", Func<int, string>? branch = null) =>
        Enumerable.Range(0, runs).Select(i => new RunWithJobs(Run(100 + i, Now.AddMinutes(-60).AddSeconds(20 * i), 2400, branch: branch?.Invoke(i) ?? "main", conclusion: conclusion), [])).ToArray();

    [Fact]
    public void ManyRunsOfOneWorkflowOnOneBranchAtOnceAreAPileUp()
    {
        var finding = Assert.Single(Find(Burst(14)));
        Assert.Equal(FindingKind.RunPileUp, finding.Kind);
        Assert.StartsWith($"{Repo} 14 runs of Build on main were under way at once at 18:14 UTC (usually 1)", finding.Line);
        Assert.Equal(3, finding.Line.Split("https://").Length - 1);
    }

    // Superseded runs end as they should, and pull requests each have a branch of their own.
    [Fact]
    public void CancelledRunsAndRunsOfDifferentBranchesAreNot()
    {
        Assert.Empty(Find(Burst(14, "cancelled")));
        Assert.Empty(Find(Burst(14, branch: i => $"feature-{i}")));
        Assert.Empty(Find(Burst(4)));
    }

    // A merge loop: eight Builds in three minutes, none cancelled yet. Ten minutes on, those still there are a pile-up.
    [Fact]
    public void FreshRunsAreNotAPileUpUntilTheyOutliveSuperseding()
    {
        RunWithJobs[] Loop(int minutesAgo) => Enumerable.Range(0, 8).Select(i => new RunWithJobs(Run(100 + i, Now.AddMinutes(-minutesAgo).AddSeconds(20 * i), conclusion: ""), [])).ToArray();
        Assert.Empty(Find(Loop(3)));
        Assert.Equal(FindingKind.RunPileUp, Assert.Single(Find(Loop(14))).Kind);
    }

    // Some jobs of a run run again: GitHub lists the rest with a new creation time and their old start.
    [Fact]
    public void JobsCarriedOverByARerunAreNoWaits()
    {
        var carried = Enumerable.Range(1, 40).Select(i => new RunWithJobs(Run(400 + i, Now.AddHours(-5), branch: $"b{i}"), [Job(Now.AddHours(-5), -4200)]));
        var at = Now.AddMinutes(-42);
        var finding = Assert.Single(Find([new RunWithJobs(Run(100, at), [Job(at, 341), Job(at, 392), Job(at, 280)]), .. carried]));
        Assert.Contains("(usually 18 s)", finding.Line);
    }

    // --- reading and choosing -------------------------------------------------------------------------------------------

    [Fact]
    public void GitHubsAnswersAreRead()
    {
        var run = Assert.Single(RunHealth.ParseRuns("""
            {"id":51136127972,"attempt":1,"name":"Pull request tests","branch":"x","status":"completed","conclusion":"success","started":"2026-12-22T18:27:39Z","updated":"2026-12-22T19:03:52Z","url":"u"}
            not json
            {"id":1}
            """));
        Assert.True(run.Completed);
        Assert.Equal(51136127972, run.Id);

        var jobs = RunHealth.ParseJobs("""
            {"name":"Changes","status":"completed","created":"2026-12-22T18:27:39Z","started":"2026-12-22T18:33:20Z","runner":"gr1","steps":[{"name":"Checkout","conclusion":"success","started":"2026-12-22T18:33:21Z","completed":"2026-12-22T18:33:30Z"},{"name":"Later","conclusion":null,"started":null,"completed":null}]}
            {"name":"Tests","status":"queued","created":"2026-12-22T18:33:40Z","started":"2026-12-22T18:33:40Z","runner":"","steps":[]}
            """);
        Assert.Equal(TimeSpan.FromSeconds(341), jobs[0].Started.Value - jobs[0].Created);
        Assert.Single(jobs[0].Steps);
        // GitHub fills started_at with created_at while a job is queued: without a runner it has not started.
        Assert.True(jobs[1].Queued && jobs[1].Started.HasNoValue);
    }

    // Those under way first, then the newest; superseded runs and ghosts are not asked about, one cancelled at a limit is.
    [Fact]
    public void TheRunsWorthAskingAbout()
    {
        WorkflowRun[] runs =
        [
            Run(1, Now.AddMinutes(-5)), Run(2, Now.AddMinutes(-9), 60, conclusion: "cancelled"), Run(3, Now.AddMinutes(-40), 1800, conclusion: "cancelled"),
            Run(4, Now.AddHours(-1), conclusion: ""), Run(5, Now.AddDays(-15), conclusion: ""),
        ];
        Assert.Equal([4L, 1L, 3L], RunHealth.WorthAsking(runs, Now).Select(r => r.Id));
    }

    // One repository is looked at by one project: the one with more open tasks in it.
    [Fact]
    public void ARepositoryBelongsToTheProjectThatWorksInItMost()
    {
        var (here, there) = (Guid.NewGuid(), Guid.NewGuid());
        TaskItem Task(Guid workspace, string repo) => new(Guid.NewGuid(), "t", Maybe.From(workspace), Deskbar.Core.Tasks.TaskStatus.InProgress, "", Maybe<string>.None, Now, Now, Now, [], [])
            { PullRequests = [new PullRequestLink("Acme", repo, 7)] };
        var board = new TaskBoard([Task(here, "shop"), Task(there, "shop"), Task(there, "shop"), Task(here, "till")]);
        TaskProject[] projects = [new(Guid.NewGuid(), "Here", [here]), new(Guid.NewGuid(), "There", [there])];
        Assert.Equal(["acme/till"], TaskInspection.RunRepos(board, projects, projects[0]));
        Assert.Equal(["acme/shop"], TaskInspection.RunRepos(board, projects, projects[1]));
    }
}
