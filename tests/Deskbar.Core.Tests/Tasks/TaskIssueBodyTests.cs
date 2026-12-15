using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The markdown body of a task's own GitHub issue (task issue, spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
// "What the issue says"). Pure text from a task and its board: nothing here calls GitHub.
public sealed class TaskIssueBodyTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 11, 9, 30, 0, TimeSpan.Zero);

    static TaskItem NewTask(string title, string description = "") =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, T0, T0, T0, [], [])
        {
            Description = description,
        };

    static TaskBoard BoardOf(params TaskItem[] tasks) => new(tasks);

    static BodyContext Context(Func<Guid, Maybe<IssueLink>>? briefingOf = null, Maybe<string> codeRepo = default) =>
        new("petre", codeRepo, briefingOf ?? (_ => Maybe<IssueLink>.None));

    static string Render(TaskItem task, TaskBoard? board = null, BodyContext? context = null) =>
        TaskIssueBody.Render(task, board ?? BoardOf(task), context ?? Context());

    [Fact]
    public void The_body_carries_the_hidden_task_line()
    {
        var task = NewTask("Cap memory");

        var body = Render(task);

        Assert.Contains($"<!-- deskbar:task {task.Id} -->", body);
        Assert.DoesNotContain("deskbar:repo", body);
        Assert.Contains(TaskLink.Markdown(task.Id), body);
        Assert.Contains("Owner: petre", body);
    }

    [Fact]
    public void The_issue_body_starts_with_its_own_button_once_known()
    {
        var task = NewTask("Cap memory");
        var self = new IssueLink("o", "r", 5);

        var known = Render(task, context: Context() with { Self = self });
        var unknown = Render(task);

        // Order: kept-by line, button, task link.
        var lines = known.Split("\n\n");
        Assert.Equal(TaskLink.StartButton(self), lines[1]);
        Assert.Equal(TaskLink.Markdown(task.Id), lines[2]);
        Assert.DoesNotContain("deskbar.app/badge", unknown);
        Assert.NotEqual(TaskIssueBody.Hash(known), TaskIssueBody.Hash(unknown));
    }

    [Fact]
    public void A_companion_body_names_the_code_repository()
    {
        var body = Render(NewTask("Cap memory"), context: Context(codeRepo: "o/r"));

        Assert.Contains("<!-- deskbar:repo o/r -->", body);
    }

    [Fact]
    public void Local_images_become_their_alt_text()
    {
        var body = Render(NewTask("Shots", "Look at ![shot](C:\\x\\a.png) here"));

        Assert.Contains("Look at shot here", body);
        Assert.DoesNotContain("C:\\", body);
    }

    [Fact]
    public void No_comment_of_the_task_reaches_the_body()
    {
        var task = NewTask("Talk") with
        {
            Comments = [new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, "a secret remark from the user")],
        };

        Assert.DoesNotContain("a secret remark", Render(task));
    }

    [Fact]
    public void An_empty_brief_says_no_context_yet()
    {
        var body = Render(NewTask("Fresh"));

        Assert.Contains("No context yet.", body);
    }

    [Fact]
    public void A_brief_is_shown_with_its_date()
    {
        var task = NewTask("Briefed") with { Brief = new TaskBrief("We chose SQLite.", T0) };

        var body = Render(task);

        Assert.Contains("We chose SQLite.", body);
        Assert.Contains("_2026-12-11 09:30 UTC_", body);
        Assert.DoesNotContain("No context yet.", body);
    }

    [Fact]
    public void A_related_task_with_an_issue_is_a_link()
    {
        var other = NewTask("Other work");
        var task = NewTask("Main") with { Related = [other.Id] };
        var issue = new IssueLink("o", "r", 9);

        var linked = Render(task, BoardOf(task, other), Context(id => id == other.Id ? issue : Maybe<IssueLink>.None));
        var plain = Render(task, BoardOf(task, other));

        Assert.Contains(issue.Url, linked);
        Assert.Contains($"task {TaskLink.Short(other.Id)}: Other work", plain);
    }

    [Fact]
    public void Parent_and_subtasks_are_listed_when_they_exist_on_the_board()
    {
        var parent = NewTask("Parent work");
        var task = NewTask("Middle") with { ParentId = parent.Id };
        var child = NewTask("Child work") with { ParentId = task.Id };

        var body = Render(task, BoardOf(parent, task, child));

        Assert.Contains("Parent work", body);
        Assert.Contains("Child work", body);
    }

    [Fact]
    public void A_huge_description_is_cut_to_fit()
    {
        var task = NewTask("Huge", new string('x', 100_000));

        var body = Render(task);

        Assert.True(body.Length <= TaskIssueBody.MaxBody);
        Assert.Contains("_Cut to fit GitHub's limit; the full text is on the task._", body);
        // Only the Brief is cut: the state and the hidden line after it stay whole.
        Assert.Contains($"<!-- deskbar:task {task.Id} -->", body);
        Assert.Contains("## State", body);
    }

    [Fact]
    public void A_huge_description_leaves_the_context_whole()
    {
        var task = NewTask("Huge", new string('x', 100_000)) with { Brief = new TaskBrief("We chose SQLite.", T0) };

        var body = Render(task);

        Assert.Contains("## Context and decisions\n\nWe chose SQLite.\n\n_2026-12-11 09:30 UTC_", body);
    }

    [Fact]
    public void Local_paths_in_free_text_do_not_survive()
    {
        var task = NewTask("Paths", "![a](C:\\x\\a (1).png) and <img src=\"C:\\y\\b.png\"> and [x](file:///C:/z/c.txt) and \\\\srv\\share\\d.txt")
            with
            {
                StatusLine = "see C:\\work\\log.txt",
                Brief = new TaskBrief("kept in D:\\notes\\n.md", T0),
                Deployed = [new DeployedPullRequest("o/r#1", T0, "from C:\\ci\\out")],
            };

        var body = Render(task);

        Assert.DoesNotContain(":\\", body);
        Assert.DoesNotContain("file://", body);
        Assert.DoesNotContain("srv", body);
        Assert.DoesNotContain(".png", body);
        Assert.Contains("(local file)", body);
    }

    [Fact]
    public void A_two_line_question_stays_one_list_item()
    {
        var task = NewTask("Ask") with { Question = "first\n# Forged\n- also" };

        var body = Render(task);

        Assert.Contains("- Open question: first # Forged - also\n", body);
    }

    [Fact]
    public void Mentions_are_neutralised_and_the_owner_is_not_pinged()
    {
        var task = NewTask("Ping") with { Question = "ask @someone", Description = "cc @other" };

        var body = Render(task);

        Assert.DoesNotContain("@someone", body, StringComparison.Ordinal);
        Assert.DoesNotContain("@other", body, StringComparison.Ordinal);
        Assert.Contains("@\u200Bsomeone", body);
        Assert.DoesNotContain("@petre", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_huge_question_is_capped_and_the_body_fits()
    {
        var task = NewTask("Ask") with { Question = new string('q', 5_000) };

        var body = Render(task);

        Assert.True(body.Length < 5_000);
        Assert.Contains("…", body);
    }

    [Fact]
    public void A_deployment_without_a_note_has_no_trailing_comma()
    {
        var task = NewTask("Dep") with { Deployed = [new DeployedPullRequest("o/r#1", T0, "")] };

        Assert.Contains("- Deployed: o/r#1\n", Render(task));
    }

    // Final review F7: forward-slash drive paths, Git Bash paths, paths with spaces under Users, home and Program Files,
    // and a user's folder name left over all go; a URL and ordinary slashes in prose survive.
    [Theory]
    [InlineData("see C:/work/log.txt now", "see (local file) now")]
    [InlineData("in /c/Users/someone/repo/x.cs now", "in (local file) now")]
    [InlineData("at C:\\Users\\Jane Doe\\Documents\\notes.txt for details", "at (local file) for details")]
    [InlineData("run C:\\Program Files (x86)\\Some App\\tool.exe today", "run (local file) today")]
    [InlineData("on /home/someone/src/app here", "on (user)/src/app here")]
    [InlineData("on /Users/someone here", "on (user) here")]
    public void Every_form_of_a_local_path_goes(string text, string expected)
    {
        var task = NewTask("Paths") with { StatusLine = text };

        Assert.Contains($"- Status: In progress, {expected}\n", Render(task));
    }

    [Theory]
    [InlineData("https://github.com/AppifySheets/Deskbar/pull/306")]
    [InlineData("http://c/d and https://example.com/c/d")]
    [InlineData("see https://example.com/home/someone/x")]
    [InlineData("and/or the /a/ word and src/a/b and ./c/x")]
    public void A_url_and_prose_survive(string text)
    {
        var task = NewTask("Links") with { StatusLine = text };

        Assert.Contains($"- Status: In progress, {text}\n", Render(task));
    }

    // PR 1 parked minor: a root-relative markdown link target ("](/d/readme.md)") looks like a Git Bash drive path but is a
    // link on the issue's own site, so the scrub leaves it alone; the same path as bare text still goes.
    [Fact]
    public void A_root_relative_markdown_link_survives_the_scrub()
    {
        var task = NewTask("Links") with { StatusLine = "read [the readme](/d/readme.md) and /d/notes.txt" };

        Assert.Contains("- Status: In progress, read [the readme](/d/readme.md) and (local file)\n", Render(task));
    }

    // Review of task 7: the link-target exemption is for plain root-relative targets only. A target under a user or home
    // folder still names this PC's account, so it is scrubbed as it is anywhere else.
    [Theory]
    [InlineData("see [log](/c/Users/jane/x.txt) now", "see [log]((local file)) now")]
    [InlineData("see [log](/home/jane/x.txt) now", "see [log]((user)/x.txt) now")]
    [InlineData("see [docs](/docs/x.md) and [readme](/d/readme.md) now", "see [docs](/docs/x.md) and [readme](/d/readme.md) now")]
    public void A_link_target_under_a_user_folder_is_still_scrubbed(string text, string expected)
    {
        var task = NewTask("Links") with { StatusLine = text };

        Assert.Contains($"- Status: In progress, {expected}\n", Render(task));
    }

    // Final review F4: free text cannot open an HTML comment that would hide State and the hidden marker lines.
    [Fact]
    public void A_comment_opener_in_free_text_is_neutralised()
    {
        var task = NewTask("Hide", "before <!-- everything after this would vanish");

        var body = Render(task);

        Assert.Contains("before <!-\u200B- everything", body);
        Assert.Equal(1, body.Split("<!--").Length - 1);
        Assert.True(TaskIssueBody.CarriesMarker(body, task.Id));
    }

    // Final review F6: the issue title is the first line, scrubbed, collapsed and cut to GitHub's 256 characters.
    [Fact]
    public void The_title_is_the_first_line_cut_to_256_characters()
    {
        var task = NewTask(new string('t', 300) + "\nsecond line");

        var title = TaskIssueBody.Title(task);

        Assert.Equal(256, title.Length);
        Assert.EndsWith("…", title);
        Assert.DoesNotContain("second", title);
        Assert.Equal("Fix @\u200Bsomeone's bug", TaskIssueBody.Title(NewTask("Fix\t @someone's bug")));
    }

    // Final review, minors: a pull request is its bare URL, so GitHub renders its state beside it.
    [Fact]
    public void A_pull_request_is_its_bare_url()
    {
        var task = NewTask("PR") with { PullRequests = [new PullRequestLink("o", "r", 5)] };

        Assert.Contains("- Pull request: https://github.com/o/r/pull/5\n", Render(task));
    }

    // Final review F4: only the trailing hidden lines name the task, never a marker quoted earlier.
    [Fact]
    public void The_marker_counts_only_on_the_trailing_hidden_lines()
    {
        var id = Guid.NewGuid();

        Assert.True(TaskIssueBody.CarriesMarker($"text\r\n\r\n<!-- deskbar:task {id} -->\r\n<!-- deskbar:repo o/r -->\r\n", id));
        Assert.False(TaskIssueBody.CarriesMarker($"<!-- deskbar:task {id} -->\n\n## State\n\n- Owner: me\n", id));
        Assert.False(TaskIssueBody.CarriesMarker($"text\n<!-- deskbar:task {Guid.NewGuid()} -->\n", id));
    }

    [Fact]
    public void The_code_repository_comes_from_the_trailing_hidden_line()
    {
        var id = Guid.NewGuid();

        Assert.Equal(Maybe.From("octo/site"), TaskIssueBody.CodeRepoOf($"text\n\n<!-- deskbar:task {id} -->\n<!-- deskbar:repo Octo/Site -->\n"));
        Assert.Equal(Maybe<string>.None, TaskIssueBody.CodeRepoOf($"text\n<!-- deskbar:task {id} -->\n"));
        Assert.Equal(Maybe<string>.None, TaskIssueBody.CodeRepoOf("text\n<!-- deskbar:repo not-a-repo -->\n"));
        Assert.Equal(Maybe<string>.None, TaskIssueBody.CodeRepoOf("text\n<!-- deskbar:repo ../x/y -->\n"));
    }

    [Fact]
    public void A_quoted_repo_marker_in_the_text_is_ignored()
    {
        var id = Guid.NewGuid();

        Assert.Equal(Maybe<string>.None, TaskIssueBody.CodeRepoOf($"<!-- deskbar:repo o/quoted -->\n\n## State\n\n<!-- deskbar:task {id} -->\n"));
        Assert.Equal("o/own", TaskIssueBody.PlacementRepo(new IssueLink("O", "Own", 1), "<!-- deskbar:repo o/quoted -->\n\ntext\n"));
        Assert.Equal("o/site", TaskIssueBody.PlacementRepo(new IssueLink("o", "site-tasks", 1), "text\n<!-- deskbar:repo o/site -->\n"));
    }

    // Deskbar task 2ee391df: a thread is placed by its own repository first, then by those its body links.
    [Fact]
    public void Placement_tries_the_marker_s_repository_then_the_thread_s_own_then_the_linked_ones()
    {
        var body = "See https://github.com/EuroCredit/EuroCredit.CRM2Alta.API/pull/12 and "
                   + "[the clone](https://github.com/o/tool.git), again https://github.com/eurocredit/eurocredit.crm2alta.api.\n"
                   + "<!-- deskbar:repo o/site -->\n";

        Assert.Equal(["o/site", "o/site-tasks", "eurocredit/eurocredit.crm2alta.api", "o/tool"],
            TaskIssueBody.PlacementRepos(new IssueLink("O", "site-tasks", 1), body));
    }

    [Fact]
    public void GitHub_s_own_pages_and_uploads_are_not_linked_repositories()
    {
        var body = "![shot](https://github.com/user-attachments/assets/abc) https://github.com/orgs/o/projects/1 "
                   + "https://github.com/settings/tokens https://github.com/o";

        Assert.Empty(TaskIssueBody.LinkedRepos(body));
    }

    [Fact]
    public void At_most_a_few_linked_repositories_are_tried()
    {
        var body = string.Join(" ", Enumerable.Range(1, 9).Select(i => $"https://github.com/o/r{i}"));

        Assert.Equal(1 + TaskIssueBody.MostLinked, TaskIssueBody.PlacementRepos(new IssueLink("o", "r1", 1), body).Count);
    }

    [Fact]
    public void The_task_id_comes_from_the_trailing_hidden_line()
    {
        var id = Guid.NewGuid();

        Assert.Equal(Maybe.From(id), TaskIssueBody.TaskIdOf($"text\r\n<!-- deskbar:task {id} -->\r\n<!-- deskbar:repo o/r -->\r\n"));
        Assert.Equal(Maybe<Guid>.None, TaskIssueBody.TaskIdOf($"<!-- deskbar:task {id} -->\n\n## State\n"));
        Assert.Equal(Maybe<Guid>.None, TaskIssueBody.TaskIdOf("text\n<!-- deskbar:task not-a-guid -->\n"));
    }

    [Fact]
    public void Thread_facts_are_parsed_from_the_jq_line()
    {
        var facts = ThreadFacts.Parse("{\"title\":\"Fix it\",\"body\":\"one\\ntwo\",\"author\":\"octo-me\",\"association\":\"MEMBER\",\"state\":\"open\",\"labels\":[\"Bug\",\"Deskbar\"],\"assignees\":[\"Octo-Me\"]}").Value;

        Assert.Equal("Fix it", facts.Title);
        Assert.Equal("one\ntwo", facts.Body);
        Assert.Equal("octo-me", facts.Author);
        Assert.Equal("MEMBER", facts.Association);
        Assert.True(facts.Open);
        Assert.Equal(["bug", "deskbar"], facts.Labels);
        Assert.Equal(["octo-me"], facts.Assignees);

        var pull = ThreadFacts.Parse("{\"title\":\"PR\",\"body\":null,\"author\":\"a\",\"association\":\"NONE\",\"state\":\"closed\",\"labels\":[],\"assignees\":[]}").Value;
        Assert.False(pull.Open);
        Assert.Equal("", pull.Body);
        Assert.Empty(pull.Assignees);
        Assert.True(ThreadFacts.Parse("nonsense").IsFailure);
    }

    [Fact]
    public void Found_issues_are_read_and_pull_requests_left_out()
    {
        var lines = "{\"number\":3,\"title\":\"A\",\"body\":\"b\",\"state\":\"closed\",\"pr\":false}\n"
            + "{\"number\":4,\"title\":\"P\",\"body\":null,\"state\":\"open\",\"pr\":true}\n";

        var found = TaskIssueBody.ParseFound("o/r", lines).Value;

        Assert.Equal([new FoundIssue(new IssueLink("o", "r", 3), "A", "b", true)], found);
        Assert.True(TaskIssueBody.ParseFound("o/r", "not json").IsFailure);
    }

    [Fact]
    public void The_hash_changes_with_the_body_only()
    {
        var a = TaskIssueBody.Hash("body");

        Assert.Equal(a, TaskIssueBody.Hash("body"));
        Assert.NotEqual(a, TaskIssueBody.Hash("body2"));
        Assert.Equal(16, a.Length);
        Assert.Equal(a.ToLowerInvariant(), a);
    }
}
