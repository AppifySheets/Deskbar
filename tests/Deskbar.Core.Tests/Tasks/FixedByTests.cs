using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// FIXED BY (Deskbar task 29187cc1). One task's work fixes another: the link lives on the fixed task (TaskItem.FixedBy),
// both chats say so, a merged pull request's "Fixes" lines make it (FixLinks, option A), and once the fixer is reported
// deployed each fixed task inherits the report and closes, unless it still has work of its own.
public sealed class FixedByTests
{
    static readonly DateTimeOffset At = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    static readonly PullRequestLink Fix = new("AppifySheets", "personalized-health", 712);
    static readonly PullRequestLink Own = new("AppifySheets", "personalized-health", 715);
    readonly Guid ws = Guid.NewGuid();
    readonly InMemoryStore store = new();

    TaskService NewService() => new(store, () => At);

    static TaskItem Of(TaskService s, Guid id) => s.Board.Tasks.Single(t => t.Id == id);

    static string Address(Guid id) => TaskLink.Web(id);

    // --- the body: which links count (option A) ------------------------------------------------------------------------

    [Fact]
    public void A_line_starting_with_fixes_counts_its_links()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var body = $"""
            [Deskbar task 610c4b07]({Address(Guid.NewGuid())})

            Fixes [task 2baa6b5b]({Address(a)}): the page was cut off.
            - Closes {Address(b)}
            """;

        Assert.Equal([a, b], FixLinks.InBody(body));
    }

    [Fact]
    public void A_list_under_a_fixes_line_or_heading_counts_until_the_list_ends()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var after = Guid.NewGuid();
        var body = $"""
            Fixes:
            - Own messages read "me" ([task b2a39f9e]({Address(a)}))

            - The mail said the name twice ([task 872113dc]({Address(b)}))

            ## Resolves
            1. Head counts ([task 71d9bd05]({Address(c)}))

            Not in this pull request: liking a message ([task ed14ee95]({Address(after)})).
            """;

        Assert.Equal([a, b, c], FixLinks.InBody(body));
    }

    [Fact]
    public void Links_that_are_only_mentioned_do_not_count()
    {
        // personalized-health #712's shape: an intro line, bullets naming each task, then "Not in this pull request".
        var body = $"""
            Fixes for what a tester wrote to iam.ge on 2026-12-05. Each has its own Deskbar task, linked below.

            - Thread page cut off on the right ([task 2baa6b5b]({Address(Guid.NewGuid())})).

            Not in this pull request: blood group ([task 02dfa98f]({Address(Guid.NewGuid())})).
            Related: [task 3c6918f0]({Address(Guid.NewGuid())})
            """;

        Assert.Empty(FixLinks.InBody(body));
    }

    [Fact]
    public void Fixed_by_is_the_opposite_claim_and_does_not_count()
    {
        Assert.Empty(FixLinks.InBody($"Fixed by [task 610c4b07]({Address(Guid.NewGuid())})"));
    }

    [Fact]
    public void Bold_and_quoted_claims_count_and_a_task_named_twice_counts_once()
    {
        var a = Guid.NewGuid();
        var body = $"""
            **Fixes** {Address(a)}
            > Resolves {Address(a)}
            """;

        Assert.Equal([a], FixLinks.InBody(body));
    }

    [Fact]
    public void The_body_is_read_from_the_rest_answer_and_a_missing_one_claims_nothing()
    {
        var a = Guid.NewGuid();
        var json = System.Text.Json.JsonSerializer.Serialize(new { state = "MERGED", body = $"Fixes {Address(a)}" });

        Assert.Equal([a], FixLinks.InPullJson(json));
        Assert.Empty(FixLinks.InPullJson("""{"state":"MERGED","body":null}"""));
        Assert.Empty(FixLinks.InPullJson("not json"));
    }

    [Fact]
    public void Two_arrivals_with_the_same_fixes_are_equal()
    {
        var a = Guid.NewGuid();
        Assert.Equal(new PullRequestArrival(PullRequestState.Merged, false) { Fixes = [a] }, new PullRequestArrival(PullRequestState.Merged, false) { Fixes = [a] });
        Assert.NotEqual(new PullRequestArrival(PullRequestState.Merged, false) { Fixes = [a] }, new PullRequestArrival(PullRequestState.Merged, false));
    }

    // --- the board -----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_link_is_read_both_ways_and_refuses_itself_and_a_loop()
    {
        var s = NewService();
        var fixer = s.AddNote("Operator thread bug reports", ws).Value;
        var fixedTask = s.AddNote("New message is a plain message", ws).Value;

        var board = s.Board.MarkFixedBy(fixedTask.Id, fixer.Id, At).Value;

        Assert.Equal(fixer.Id, board.FixedByTarget(board.Tasks.Single(t => t.Id == fixedTask.Id)).Value.Id);
        Assert.Equal([fixedTask.Id], board.FixesOf(fixer.Id).Select(t => t.Id));
        Assert.Same(board, board.MarkFixedBy(fixedTask.Id, fixer.Id, At).Value);
        Assert.True(board.MarkFixedBy(fixer.Id, fixer.Id, At).IsFailure);
        Assert.True(board.MarkFixedBy(fixer.Id, fixedTask.Id, At).IsFailure);
    }

    [Fact]
    public void Unmarking_and_deleting_the_fixer_drop_the_link()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        var board = s.Board.MarkFixedBy(fixedTask.Id, fixer.Id, At).Value;

        Assert.True(board.UnmarkFixedBy(fixedTask.Id, At).Value.Tasks.Single(t => t.Id == fixedTask.Id).FixedBy.HasNoValue);
        Assert.True(board.Delete(fixer.Id, At).Value.Tasks.Single(t => t.Id == fixedTask.Id).FixedBy.HasNoValue);
    }

    [Fact]
    public void The_link_survives_a_save_and_a_load()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;

        Assert.True(s.MarkFixedBy(fixedTask.Id, fixer.Id).IsSuccess);

        var dir = Path.Combine(Path.GetTempPath(), $"deskbar-fixedby-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var json = new JsonTaskStore(dir);
            Assert.True(json.Save(s.Board).IsSuccess);
            Assert.Equal(fixer.Id, json.Load().Value.Tasks.Single(t => t.Id == fixedTask.Id).FixedBy.Value);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // --- the service: lines, the deploy cascade, the body --------------------------------------------------------------

    [Fact]
    public void Both_chats_say_it_when_the_link_is_made()
    {
        var s = NewService();
        var fixer = s.AddNote("Operator thread bug reports", ws).Value;
        var fixedTask = s.AddNote("New message is a plain message", ws).Value;

        Assert.True(s.MarkFixedBy(fixedTask.Id, fixer.Id).IsSuccess);

        Assert.Equal($"Fixed by [Operator thread bug reports]({Address(fixer.Id)})", Assert.Single(Of(s, fixedTask.Id).Comments).Markdown);
        Assert.Equal($"Fixes [New message is a plain message]({Address(fixedTask.Id)})", Assert.Single(Of(s, fixer.Id).Comments).Markdown);
        // The same link again writes nothing more.
        Assert.True(s.MarkFixedBy(fixedTask.Id, fixer.Id).IsSuccess);
        Assert.Single(Of(s, fixedTask.Id).Comments);
    }

    [Fact]
    public void The_fixers_deploy_closes_the_fixed_task_with_the_same_evidence()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.MarkFixedBy(fixedTask.Id, fixer.Id);

        Assert.True(s.MarkDeployed(fixer.Id, "2026.12.05.26 in the portal").IsSuccess);

        var closed = Of(s, fixedTask.Id);
        Assert.Equal(TaskStatus.Closed, closed.Status);
        var report = Assert.Single(closed.Deployed);
        Assert.Equal(Fix.Key, report.Key);
        Assert.Equal("2026.12.05.26 in the portal", report.Note);
        Assert.Contains(closed.Comments, c => c.Markdown.StartsWith("Closed: the fix in [Fixer]", StringComparison.Ordinal));
    }

    [Fact]
    public void A_fixed_task_with_a_question_or_its_own_pull_request_stays_open_and_says_why()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var asking = s.AddNote("Asks", ws).Value;
        var owning = s.AddNote("Has its own pull request", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.AddPullRequest(owning.Id, Own);
        s.Ask(asking.Id, "Which colour?");
        s.MarkFixedBy(asking.Id, fixer.Id);
        s.MarkFixedBy(owning.Id, fixer.Id);

        s.MarkDeployed(fixer.Id, "seen running");

        Assert.NotEqual(TaskStatus.Closed, Of(s, asking.Id).Status);
        Assert.Contains(Of(s, asking.Id).Comments, c => c.Markdown.EndsWith("this task stays open: it still asks you something", StringComparison.Ordinal));
        Assert.NotEqual(TaskStatus.Closed, Of(s, owning.Id).Status);
        Assert.Empty(Of(s, owning.Id).Deployed);
    }

    [Fact]
    public void A_link_made_after_the_fixers_deploy_closes_the_fixed_task_at_once()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.MarkDeployed(fixer.Id, "seen running");

        Assert.True(s.MarkFixedBy(fixedTask.Id, fixer.Id).IsSuccess);

        Assert.Equal(TaskStatus.Closed, Of(s, fixedTask.Id).Status);
    }

    [Fact]
    public void A_merged_pull_requests_fixes_lines_link_the_tasks_to_the_task_that_recorded_it()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        var already = s.AddNote("Fixed elsewhere", ws).Value;
        var other = s.AddNote("Other fixer", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.MarkFixedBy(already.Id, other.Id);
        var build = new RunningBuild("AppifySheets", "Deskbar", "2.6.200", "abcdef1");

        s.Arrived(build, new Dictionary<string, PullRequestArrival>
        {
            [Fix.Key] = new(PullRequestState.Merged, false) { Fixes = [fixedTask.Id, already.Id, fixer.Id, Guid.NewGuid()] },
        });

        Assert.Equal(fixer.Id, Of(s, fixedTask.Id).FixedBy.Value);
        // A task already fixed by another keeps its link, and the pull request's own task is never linked to itself.
        Assert.Equal(other.Id, Of(s, already.Id).FixedBy.Value);
        Assert.True(Of(s, fixer.Id).FixedBy.HasNoValue);
    }

    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.200", "abcdef1");

    // Review finding 1: a link removed by hand does not come back from the body at the next look.
    [Fact]
    public void A_link_removed_by_hand_is_not_made_again_from_the_body()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Fix.Key] = new(PullRequestState.Merged, false) { Fixes = [fixedTask.Id] } });
        Assert.True(s.UnmarkFixedBy(fixedTask.Id).IsSuccess);

        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        s.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Fix.Key] = new(PullRequestState.Merged, false) { Fixes = [fixedTask.Id] } });

        Assert.True(Of(s, fixedTask.Id).FixedBy.HasNoValue);
    }

    // Deskbar task d7fe85a5: Deskbar renames "GH-12 ..." titles, and a session renames its own task. What Deskbar already
    // said about a fixer is recognised by the fixer's id, so neither a removed link nor a reopened task is undone by it.
    [Fact]
    public void A_renamed_fixer_does_not_make_a_removed_link_again_or_close_a_reopened_task()
    {
        var s = NewService();
        var fixer = s.AddNote("GH-12 Fixer", ws).Value;
        var removed = s.AddNote("Link removed", ws).Value;
        var reopened = s.AddNote("Reopened", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        var merged = new Dictionary<string, PullRequestArrival> { [Fix.Key] = new(PullRequestState.Merged, false) { Fixes = [removed.Id] } };
        s.Arrived(Build, merged);
        s.UnmarkFixedBy(removed.Id);
        s.MarkFixedBy(reopened.Id, fixer.Id);
        s.MarkDeployed(fixer.Id, "seen running");
        Assert.Equal(TaskStatus.Closed, Of(s, reopened.Id).Status);
        Assert.True(s.Reopen(reopened.Id).IsSuccess);

        Assert.True(s.Rename(fixer.Id, "stock issue #12 Fixer").IsSuccess);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        s.Arrived(Build, merged);

        Assert.True(Of(s, removed.Id).FixedBy.HasNoValue);
        Assert.NotEqual(TaskStatus.Closed, Of(s, reopened.Id).Status);
    }

    // Review finding 2: a deploy of an older pull request of the fixer does not close what a newer one fixes.
    [Fact]
    public void An_older_deploy_of_the_fixer_does_not_close_what_its_newer_pull_request_fixes()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Own);
        s.MarkDeployed(fixer.Id, "last week's build");
        s.AddPullRequest(fixer.Id, Fix);

        s.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Fix.Key] = new(PullRequestState.Merged, false) { Fixes = [fixedTask.Id] } });

        Assert.Equal(fixer.Id, Of(s, fixedTask.Id).FixedBy.Value);
        Assert.NotEqual(TaskStatus.Closed, Of(s, fixedTask.Id).Status);
        s.MarkDeployed(fixer.Id, "today's build");
        Assert.Equal(TaskStatus.Closed, Of(s, fixedTask.Id).Status);
    }

    // Review finding 3: an own pull request closed without a merge holds nothing.
    [Fact]
    public void An_own_pull_request_closed_unmerged_does_not_hold_the_fixed_task()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.AddPullRequest(fixedTask.Id, Own);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Own.Key] = new(PullRequestState.Closed, false) });
        s.MarkFixedBy(fixedTask.Id, fixer.Id);

        s.MarkDeployed(fixer.Id, "seen running");

        Assert.Equal(TaskStatus.Closed, Of(s, fixedTask.Id).Status);
    }

    // Review finding 4: a task held by its own pull request closes at the next look once that is deployed, with no
    // second stays-open line; and a task Petre reopened after such a close is not closed again.
    [Fact]
    public void A_held_task_closes_once_its_hold_clears_and_a_reopened_one_stays_open()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);
        s.AddPullRequest(fixedTask.Id, Own);
        s.MarkFixedBy(fixedTask.Id, fixer.Id);
        s.MarkDeployed(fixer.Id, "seen running");
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        Assert.NotEqual(TaskStatus.Closed, Of(s, fixedTask.Id).Status);
        Assert.Single(Of(s, fixedTask.Id).Comments, c => c.Markdown.Contains("stays open", StringComparison.Ordinal));

        s.MarkDeployed(fixedTask.Id, "its own change seen running");
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        Assert.Equal(TaskStatus.Closed, Of(s, fixedTask.Id).Status);

        Assert.True(s.Reopen(fixedTask.Id).IsSuccess);
        s.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        Assert.NotEqual(TaskStatus.Closed, Of(s, fixedTask.Id).Status);
    }

    [Fact]
    public void Fixed_in_and_a_fixed_by_item_under_fixes_do_not_count()
    {
        var a = Guid.NewGuid();
        var body = $"""
            Fixed in {Address(Guid.NewGuid())}
            Closed in favour of {Address(Guid.NewGuid())}
            Fixes:
            - {Address(a)}
            - Fixed by {Address(Guid.NewGuid())}
            """;

        Assert.Equal([a], FixLinks.InBody(body));
    }

    [Fact]
    public void An_open_pull_requests_body_links_nothing()
    {
        var s = NewService();
        var fixer = s.AddNote("Fixer", ws).Value;
        var fixedTask = s.AddNote("Fixed", ws).Value;
        s.AddPullRequest(fixer.Id, Fix);

        s.Arrived(new RunningBuild("AppifySheets", "Deskbar", "2.6.200", "abcdef1"), new Dictionary<string, PullRequestArrival>
        {
            [Fix.Key] = new(PullRequestState.Open, false) { Fixes = [fixedTask.Id] },
        });

        Assert.True(Of(s, fixedTask.Id).FixedBy.HasNoValue);
    }

    [Fact]
    public void The_links_block_names_the_fixer_and_the_fixed_tasks()
    {
        var s = NewService();
        var fixer = s.AddNote("Operator thread bug reports", ws).Value;
        var fixedTask = s.AddNote("New message is a plain message", ws).Value;
        s.MarkFixedBy(fixedTask.Id, fixer.Id);

        var onFixed = SessionBriefing.Links(s.Board.Links(fixedTask.Id).Value, _ => Maybe<string>.None);
        var onFixer = SessionBriefing.Links(s.Board.Links(fixer.Id).Value, _ => Maybe<string>.None);

        Assert.Contains("This task was fixed by the work of:", onFixed);
        Assert.Contains("Operator thread bug reports", onFixed);
        Assert.Contains("This task's work fixes these too", onFixer);
        Assert.Contains("New message is a plain message", onFixer);
    }

    sealed class InMemoryStore : ITaskStore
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
