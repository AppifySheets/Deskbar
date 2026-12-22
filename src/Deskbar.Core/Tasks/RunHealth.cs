using CSharpFunctionalExtensions;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

// GITHUB ACTIONS RUNS THAT ARE SLOW, STUCK OR PILED UP, worked out without a model (Deskbar tasks a4dc53da and 08f94ea2).
// Part of the task inspector (TaskInspection): this class reads a snapshot of each repository's recent runs and answers
// findings; the project's assistant files the task (AssistantWakes, TaskInspection.RunAdvice).
//
// WHY HERE AND NOT A SCHEDULED WORKFLOW. A workflow runs on the runners it would watch: on 2026-12-22 every job of
// personalized-health waited in the runner provider's queue, up to 68 minutes, and a watching job would have waited with
// them. GitHub's own timeout-minutes does not count the time in the queue either, so no limit in a workflow file catches it.
//
// THE THREE CHECKS, and the days they come from:
//   * RunnerWait: WaitJobs jobs or more waited WaitAfter or longer for a runner in the last Recent (2026-12-22: 341, 392
//     and 280 seconds in one run while nothing else ran, against a usual 18). A single long wait is not reported: a job
//     held back by its own concurrency group waits the same way once it has run, and GitHub's answer does not say which.
//   * SlowStep: a step that took, or has been running for, SlowTimes its usual time or longer AND SlowExtra more than it
//     (2026-12-22: a Test step of 945 seconds against a median of 417; 2026-12-19: Deskbar's Test step still running after
//     30 minutes against a usual 6). The step, not the run, so the finding names where it is stuck, and so that a run that
//     only waited in the queue is not also called slow.
//   * RunPileUp: PileUp runs or more of one workflow on one branch under way at once (2026-12-22: 14 Builds on main after
//     about 30 merges in eight minutes), and twice the usual number or more. Runs that were cancelled do not count:
//     superseding each other is how they should end. One still under way counts only after SettleAfter, because a merge loop
//     starts eight in three minutes and the newer ones cancel the older within seven (measured the same evening).
//
// THE THRESHOLDS WERE REPLAYED on the 369 runs of personalized-health from 2026-12-19 to 12-22: nothing fires on the first
// three days, and on the 22nd each of the three does. The usual times: a wait of 18 seconds, a Test step of 420, and never
// 3 runs of one workflow side by side on a branch.
//
// THE USUAL comes from the same snapshot's older evidence, the last hundred runs, at least MinSamples of them. For a step it
// is the median. For a wait it is the lower quartile: on a busy day a hundred runs reach back only to the morning, so a queue
// stuck for hours raises its own median (measured 2026-12-22, when the evening's waits passed for usual after the
// afternoon's), while the quickest quarter still shows what a free runner takes. The usual wait is only shown, never part of
// the rule: a limit that grew with it (5 times the usual, tried first) went silent for the same reason when Deskbar started
// in the middle of an outage and had read little else. One over a quarter of the limit is the outage's own and is not shown.
// A step with less history has no usual and is never called slow.
//
// ONE FINDING PER KIND AND REPOSITORY, however many runs show it: the line carries the worst ones as links. It is handed on
// once per kind, repository and day (Finding.Since, AssistantWakes), so a queue stuck all afternoon is one report.
public static class RunHealth
{
    /// <summary>Only what waited, ran or piled up this recently is a finding: older evidence says what is usual.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromHours(2);

    /// <summary>A job that waited this long for a runner waited too long.</summary>
    public static readonly TimeSpan WaitAfter = TimeSpan.FromMinutes(4);

    /// <summary>This many such jobs make a finding (see the header for why one is not enough).</summary>
    public const int WaitJobs = 3;

    /// <summary>A step is slow at this many times its usual time...</summary>
    public const int SlowTimes = 2;

    /// <summary>...and at least this much over it, so a five second step that took fifteen is not news.</summary>
    public static readonly TimeSpan SlowExtra = TimeSpan.FromMinutes(3);

    /// <summary>This many runs of one workflow under way at once on one branch are a pile-up.</summary>
    public const int PileUp = 5;

    /// <summary>A run under way counts toward a pile-up once it is this old: a superseded one is cancelled by then.</summary>
    public static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(10);

    /// <summary>How many earlier times it takes to say what is usual.</summary>
    public const int MinSamples = 5;

    /// <summary>
    /// A run that began longer ago than this is left out. GitHub cancels a job queued for a day, yet a few runs stay
    /// "queued" for good (three of personalized-health's from 2026-12-07 cannot even be cancelled): ghosts, not a queue.
    /// </summary>
    public static readonly TimeSpan Ghost = TimeSpan.FromHours(24);

    /// <summary>At most this many links in one finding.</summary>
    public const int Links = 3;

    /// <summary>How often a repository's runs are asked for (ManagerActions).</summary>
    public static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(15);

    /// <summary>
    /// At most this many runs' jobs are asked for in one look, one request each, shared evenly by its repositories. A
    /// finished run's jobs never change, so they are asked once (GitHubCli keeps them) and the first looks after a start
    /// fill the history in. The limit is there for those: the user's sessions and Deskbar's watches share 5000 requests an hour.
    /// </summary>
    public const int JobsPerLook = 40;

    /// <summary>The path of a repository's latest runs, one page.</summary>
    public static string RunsPath(string repository) => $"repos/{repository}/actions/runs?per_page=100";

    /// <summary>The path of one run's jobs, of its latest attempt.</summary>
    public static string JobsPath(string repository, long run) => $"repos/{repository}/actions/runs/{run}/jobs?per_page=100";

    /// <summary>The --jq that makes one JSON line per run, as <see cref="ParseRuns"/> reads it. The start is the attempt's, so a run started again the next day does not read as a day long.</summary>
    public const string RunsJq = ".workflow_runs[] | {id, attempt: .run_attempt, name, branch: .head_branch, status, conclusion, started: .run_started_at, updated: .updated_at, url: .html_url}";

    /// <summary>The --jq that makes one JSON line per job with its steps, as <see cref="ParseJobs"/> reads it.</summary>
    public const string JobsJq = ".jobs[] | {name, status, created: .created_at, started: .started_at, runner: .runner_name, steps: [.steps[]? | {name, conclusion, started: .started_at, completed: .completed_at}]}";

    /// <summary>The runs in gh's answer to <see cref="RunsPath"/>; a line that does not read is left out.</summary>
    public static IReadOnlyList<WorkflowRun> ParseRuns(string jqLines) =>
        Lines(jqLines, json => new WorkflowRun(
            json.GetProperty("id").GetInt64(),
            json.GetProperty("attempt").GetInt32(),
            Text(json, "name"),
            Text(json, "branch"),
            Text(json, "status") == "completed",
            Text(json, "conclusion"),
            Time(json, "started").Value,
            Time(json, "updated").Value,
            Text(json, "url")));

    /// <summary>The jobs in gh's answer to <see cref="JobsPath"/>; a line that does not read is left out.</summary>
    public static IReadOnlyList<RunJob> ParseJobs(string jqLines) =>
        Lines(jqLines, json => new RunJob(
            Text(json, "name"),
            Text(json, "status") == "queued",
            Time(json, "created").Value,
            // GitHub fills started_at with created_at on a job still in the queue: only a job with a runner has started.
            Text(json, "runner").Length > 0 ? Time(json, "started") : Maybe<DateTimeOffset>.None,
            json.GetProperty("steps").EnumerateArray()
                .Where(step => Time(step, "started").HasValue)
                .Select(step => new RunStep(Text(step, "name"), Text(step, "conclusion"), Time(step, "started").Value, Time(step, "completed")))
                .ToList()));

    /// <summary>
    /// The runs whose jobs a scan should ask for, the ones that matter most first: those still under way, then the newest.
    /// A run a newer one superseded within minutes says nothing about waits or steps; one cancelled after longer may have
    /// hit a time limit, which is exactly a slow step. Ghosts are left out.
    /// </summary>
    public static IReadOnlyList<WorkflowRun> WorthAsking(IReadOnlyList<WorkflowRun> runs, DateTimeOffset now) =>
        runs.Where(r => r.Completed ? r.Conclusion != "cancelled" || r.Updated - r.Started >= SettleAfter : now - r.Started < Ghost)
            .OrderBy(r => r.Completed)
            .ThenByDescending(r => r.Started)
            .ToList();

    /// <summary>Every problem in the snapshot, at most one of each kind per repository.</summary>
    public static IReadOnlyList<Finding> Find(RunSnapshot snapshot) =>
        snapshot.Repositories
            .SelectMany(repo => new[] { Waits(repo, snapshot.At), SlowSteps(repo, snapshot.At), PileUps(repo, snapshot.At) })
            .Where(finding => finding.HasValue)
            .Select(finding => finding.Value)
            .ToList();

    // RunnerWait. A job that got its runner waited from its creation until then; one still queued, until now. A job held by
    // its concurrency group or an approval is "pending" or "waiting", not "queued", so while it waits it is not counted.
    static Maybe<Finding> Waits(RepositoryRuns repo, DateTimeOffset at)
    {
        var all = repo.Runs
            .SelectMany(run => run.Jobs
                // When only some jobs of a run are run again, GitHub lists the others as created anew with their old start: no wait.
                .Where(job => job.Started.Map(started => started >= job.Created).GetValueOrDefault(false) || job.Queued && at - job.Created < Ghost)
                .Select(job => (Run: run.Run, Until: job.Started.GetValueOrDefault(at), Took: job.Started.GetValueOrDefault(at) - job.Created, Waiting: job.Started.HasNoValue)))
            .ToList();
        var usual = Usual(all.Where(w => at - w.Until > Recent).Select(w => w.Took.TotalSeconds), 0.25).Map(TimeSpan.FromSeconds).Where(u => u <= WaitAfter / 4);
        var late = all.Where(w => at - w.Until <= Recent && w.Took >= WaitAfter).OrderByDescending(w => w.Took).ToList();
        if (late.Count < WaitJobs) return Maybe<Finding>.None;
        var waiting = late.Count(w => w.Waiting);
        return new Finding(FindingKind.RunnerWait, Maybe<Guid>.None,
            $"{repo.Repository} {late.Count} jobs waited {Took(WaitAfter)} or longer for a runner in the last {TaskInspection.Took(Recent)}"
            + (waiting > 0 ? $", {waiting} of them still waiting" : "")
            + $", the longest {Took(late[0].Took)}"
            + usual.Map(u => $" (usually {Took(u)})").GetValueOrDefault("")
            + $": {Urls(late.Select(w => w.Run.Url))}")
            { Since = late.Max(w => w.Until) };
    }

    // SlowStep. Each step is measured against the green ones of the same step before it: the workflow, the job's name less
    // what stands in brackets at its end ("Tests (L3.1, L6.2)" names what one run selected, "Tests (L6.2)" the next), and
    // the step's name. A job whose full name has a history of its own is measured against that alone: brackets are also how
    // GitHub names the jobs of a matrix, and "tests (0 of 2)" may always take twice as long as "tests (1 of 2)". A step still running counts for as long as it has run.
    static Maybe<Finding> SlowSteps(RepositoryRuns repo, DateTimeOffset at)
    {
        var slow = repo.Runs
            .Where(run => run.Run.Completed || at - run.Run.Started < Ghost)
            .SelectMany(run => run.Jobs.SelectMany(job => job.Steps
                // A step nobody finished in a run that has ended has no length to speak of.
                .Where(step => step.Completed.HasValue || !run.Run.Completed)
                .Select(step => (run.Run, Step: step, FullJob: job.Name, Key: (run.Run.Name, Job: JobName(job.Name), Step: step.Name),
                    Until: step.Completed.GetValueOrDefault(at), Took: step.Completed.GetValueOrDefault(at) - step.Started))))
            .GroupBy(s => s.Key)
            .SelectMany(same =>
            {
                var green = same.Where(s => s.Step.Conclusion == "success").ToList();
                return same.Where(s => at - s.Until <= Recent && s.Took >= SlowExtra)
                    .Select(s => (Slow: s, Before: green.Where(g => g.Until < s.Step.Started).ToList()))
                    .Select(x => (x.Slow, Usual: Median(x.Before.Where(g => g.FullJob == x.Slow.FullJob).Select(g => g.Took))
                        .Or(() => Median(x.Before.Select(g => g.Took)))))
                    .Where(x => x.Usual.HasValue && x.Slow.Took >= x.Usual.Value * SlowTimes && x.Slow.Took - x.Usual.Value >= SlowExtra);
            })
            .OrderByDescending(x => x.Slow.Took - x.Usual.Value)
            .ToList();
        return slow.Count == 0
            ? Maybe<Finding>.None
            : new Finding(FindingKind.SlowStep, Maybe<Guid>.None,
                $"{repo.Repository} slow steps in the last {TaskInspection.Took(Recent)}: "
                + string.Join("; ", slow.Take(Links).Select(x =>
                    $"\"{x.Slow.Step.Name}\" of {x.Slow.Key.Name}, {x.Slow.Key.Job}, {(x.Slow.Step.Completed.HasValue ? "took" : "is still running after")} {Took(x.Slow.Took)} (usually {Took(x.Usual.Value)}): {x.Slow.Run.Url}"))
                + (slow.Count > Links ? $"; and {slow.Count - Links} more" : ""))
                { Since = slow.Max(x => x.Slow.Until) };
    }

    // RunPileUp. The count only ever rises as a run starts, so it is taken at each start: how many runs of that workflow on
    // that branch were under way then. The usual is the lower quartile of the counts at earlier starts, as for the waits.
    static Maybe<Finding> PileUps(RepositoryRuns repo, DateTimeOffset at) =>
        repo.Runs.Select(r => r.Run)
            .Where(run => run.Conclusion != "cancelled" && (run.Completed || at - run.Started >= SettleAfter && at - run.Started < Ghost))
            .GroupBy(run => (run.Name, run.Branch))
            .Select(same =>
            {
                var counts = same.Select(run => (run.Started,
                    Together: same.Where(other => other.Started <= run.Started && (!other.Completed || other.Updated > run.Started)).ToList())).ToList();
                return (same.Key, Worst: counts.Where(c => at - c.Started <= Recent).OrderByDescending(c => c.Together.Count).ThenByDescending(c => c.Started).TryFirst(),
                    Usual: Usual(counts.Where(c => at - c.Started > Recent).Select(c => (double)c.Together.Count), 0.25));
            })
            .Where(x => x.Worst.HasValue && x.Worst.Value.Together.Count >= Math.Max(PileUp, 2 * x.Usual.GetValueOrDefault(0)))
            .OrderByDescending(x => x.Worst.Value.Together.Count)
            .TryFirst()
            .Map(x => new Finding(FindingKind.RunPileUp, Maybe<Guid>.None,
                $"{repo.Repository} {x.Worst.Value.Together.Count} runs of {x.Key.Name} on {x.Key.Branch} were under way at once at {x.Worst.Value.Started.ToUniversalTime().ToString("HH:mm", CultureInfo.InvariantCulture)} UTC"
                + x.Usual.Map(u => $" (usually {(int)u})").GetValueOrDefault("")
                + $": {Urls(x.Worst.Value.Together.OrderByDescending(r => (r.Completed ? r.Updated : at) - r.Started).Select(r => r.Url))}")
                { Since = x.Worst.Value.Started });

    static string JobName(string name) => TrailingBrackets.Replace(name, "");
    static readonly Regex TrailingBrackets = new(@"\s*\([^()]*\)$", RegexOptions.CultureInvariant);

    // The worst few runs, each once; the count in the line says how many there were.
    static string Urls(IEnumerable<string> urls) => string.Join(" , ", urls.Distinct().Take(Links));

    static Maybe<TimeSpan> Median(IEnumerable<TimeSpan> times) => Usual(times.Select(t => t.TotalSeconds), 0.5).Map(TimeSpan.FromSeconds);

    // The value `share` of the way up the sorted values (0.5 is the middle one), or none with fewer than MinSamples.
    static Maybe<double> Usual(IEnumerable<double> values, double share)
    {
        var sorted = values.Order().ToList();
        return sorted.Count < MinSamples ? Maybe<double>.None : sorted[(int)((sorted.Count - 1) * share)];
    }

    /// <summary>A length as the numbers are compared: "18 s", "6 min 32 s", "1 h 8 min". TaskInspection.Took rounds to whole hours, too coarse here.</summary>
    public static string Took(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min"
        : span.TotalMinutes >= 1 ? span.Seconds == 0 ? $"{span.Minutes} min" : $"{span.Minutes} min {span.Seconds} s"
        : $"{(int)span.TotalSeconds} s";

    static IReadOnlyList<T> Lines<T>(string jqLines, Func<JsonElement, T> read) =>
        jqLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Read(line, read))
            .Where(item => item.HasValue)
            .Select(item => item.Value)
            .ToList();

    static Maybe<T> Read<T>(string line, Func<JsonElement, T> read)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            return Maybe.From(read(json.RootElement));
        }
        // A line that is no JSON, lacks a field or has no start time: GitHub answered something this does not know.
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Maybe<T>.None;
        }
    }

    static string Text(JsonElement json, string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    static Maybe<DateTimeOffset> Time(JsonElement json, string name) =>
        DateTimeOffset.TryParse(Text(json, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? Maybe.From(time) : Maybe<DateTimeOffset>.None;
}

/// <summary>What GitHub said at <paramref name="At"/> about the recent runs of each repository asked for.</summary>
public sealed record RunSnapshot(DateTimeOffset At, IReadOnlyList<RepositoryRuns> Repositories);

/// <summary>One repository ("owner/name") and its latest runs, newest first.</summary>
public sealed record RepositoryRuns(string Repository, IReadOnlyList<RunWithJobs> Runs);

/// <summary>A run and its jobs; none when they were not asked for (superseded, or past the scan's limit).</summary>
public sealed record RunWithJobs(WorkflowRun Run, IReadOnlyList<RunJob> Jobs);

/// <summary>A workflow run's latest attempt. <paramref name="Updated"/> is when it ended once <paramref name="Completed"/>.</summary>
public sealed record WorkflowRun(long Id, int Attempt, string Name, string Branch, bool Completed, string Conclusion,
    DateTimeOffset Started, DateTimeOffset Updated, string Url);

/// <summary>A job: whether it is in the runner queue now, when it entered it, and when a runner took it (none while none has).</summary>
public sealed record RunJob(string Name, bool Queued, DateTimeOffset Created, Maybe<DateTimeOffset> Started, IReadOnlyList<RunStep> Steps);

/// <summary>A step that has started; <paramref name="Completed"/> is none while it runs.</summary>
public sealed record RunStep(string Name, string Conclusion, DateTimeOffset Started, Maybe<DateTimeOffset> Completed);
