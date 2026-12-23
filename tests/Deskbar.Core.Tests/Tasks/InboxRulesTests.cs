using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The pure rules of the Claude inbox (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "The flow" steps 6-9 and "Rules"): reading the assigned threads, the claim comment that settles which PC takes a
// thread, whether a person (not a bot) made the assignment, and what the inbox does with each thread.
public sealed class InboxRulesTests
{
    static readonly DateTimeOffset T = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Issue3 = new("o", "r", 3);

    static IssueComment Comment(long id, string login, string body, string association = "MEMBER", bool bot = false) =>
        new(id, login, body, $"https://github.com/o/r/issues/3#issuecomment-{id}", null, association, bot);

    static InboxThread Thread(DateTimeOffset updated, IssueLink? link = null) =>
        new(link ?? Issue3, "Why this cache?", "Question", "asker", "MEMBER", updated, false);

    static TaskItem Task(TaskStatus status, IssueSide side, IssueLink? link = null) =>
        new TaskItem(Guid.NewGuid(), "a task", Maybe<Guid>.None, status, "", Maybe<string>.None, T, T, T, [], [])
        {
            Issues = [new TaskIssue(link ?? Issue3, side, null, false)],
        };

    [Fact]
    public void Parse_reads_issue_and_pull_threads()
    {
        var threads = InboxRules.ParseThreads("""
            {"url":"https://github.com/o/r/issues/3","title":"Issue title","body":"Issue body","author":"ann","association":"MEMBER","updated":"2026-12-10T12:00:00Z"}
            {"url":"https://github.com/o/r/pull/7","title":"PR title","body":null,"author":"ben","association":"COLLABORATOR","updated":"2026-12-10T12:05:00Z"}
            """, intake: false);

        Assert.Equal(2, threads.Count);
        Assert.Equal(new IssueLink("o", "r", 3, IssueKind.Issue), threads[0].Link);
        Assert.Equal("Issue title", threads[0].Title);
        Assert.Equal("Issue body", threads[0].Body);
        Assert.Equal("ann", threads[0].Author);
        Assert.Equal("MEMBER", threads[0].AuthorAssociation);
        Assert.Equal(T, threads[0].UpdatedAt);
        Assert.False(threads[0].Intake);
        Assert.Equal(new IssueLink("o", "r", 7, IssueKind.PullRequest), threads[1].Link);
        Assert.Equal("PR title", threads[1].Title);
        Assert.Equal("", threads[1].Body);
        Assert.Equal("ben", threads[1].Author);
        Assert.Equal("COLLABORATOR", threads[1].AuthorAssociation);
        Assert.Equal(T.AddMinutes(5), threads[1].UpdatedAt);
    }

    // GitHub's issues endpoint lists pull requests too: a team intake answer keeps its issues only.
    [Fact]
    public void Intake_keeps_issues_only()
    {
        var threads = InboxRules.ParseThreads("""
            {"url":"https://github.com/o/r/issues/3","title":"Issue title","body":"Issue body","author":"ann","association":"MEMBER","updated":"2026-12-10T12:00:00Z"}
            {"url":"https://github.com/o/r/pull/7","title":"PR title","body":null,"author":"ben","association":"COLLABORATOR","updated":"2026-12-10T12:05:00Z"}
            """, intake: true);

        var thread = Assert.Single(threads);
        Assert.Equal(new IssueLink("o", "r", 3, IssueKind.Issue), thread.Link);
        Assert.True(thread.Intake);
    }

    // A new question after a close: trusted, no claim, from the other side (another login, or this login with the asker
    // marker), written after the close. A bot, an own plain comment or one written before the close is none.
    [Fact]
    public void Asked_since_needs_a_person_on_the_other_side_after_the_close()
    {
        static IssueComment At(long id, string login, string body, DateTimeOffset created, string association = "MEMBER", bool bot = false) =>
            Comment(id, login, body, association, bot) with { Created = created };

        Assert.True(InboxRules.AskedSince([At(1, "colleague", "Again?", T.AddMinutes(1))], "p", T));
        Assert.True(InboxRules.AskedSince([At(1, "p", TaskIssues.AskerMarker + "\nAgain?", T.AddMinutes(1))], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "colleague", "Again?", T.AddMinutes(-1))], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "ci[bot]", "Build passed", T.AddMinutes(1), bot: true)], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "p", "Pushed a fix", T.AddMinutes(1))], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "stranger", "Hi", T.AddMinutes(1), "NONE")], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "rival", InboxRules.ClaimBody(Guid.NewGuid(), "rival", "PC"), T.AddMinutes(1))], "p", T));
    }

    // An issue's asking side writes the business marker; under this very login it counts whatever the association (a
    // private org membership reads CONTRIBUTOR). The receiving side's own markers never count as a question.
    [Fact]
    public void Asked_since_counts_an_own_business_follow_up_on_an_issue()
    {
        static IssueComment At(long id, string login, string body, string association) =>
            Comment(id, login, body, association, false) with { Created = T.AddMinutes(1) };

        Assert.True(InboxRules.AskedSince([At(1, "p", TaskIssues.BusinessMarker + "\nOne more thing", "CONTRIBUTOR")], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "p", TaskIssues.ExecutorMarker + "\nDone", "CONTRIBUTOR")], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "p", TaskIssues.AuthorMarker + "\nDone", "MEMBER")], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "p", "One more thing", "MEMBER")], "p", T));
        // Deskbar-reports #60: the marker as the last line counts as it does on the first.
        Assert.True(InboxRules.AskedSince([At(1, "p", "One more thing\n" + TaskIssues.BusinessMarker, "CONTRIBUTOR")], "p", T));
        Assert.False(InboxRules.AskedSince([At(1, "p", "Done\n" + TaskIssues.ExecutorMarker, "CONTRIBUTOR")], "p", T));
    }

    [Fact]
    public void Claim_round_trips()
    {
        var g = Guid.NewGuid();
        var body = InboxRules.ClaimBody(g, "p", "PC1");

        Assert.Equal(g, InboxRules.ClaimOf(body).Value);
        Assert.Equal("Taken by p's Deskbar on PC1.", body.Split('\n')[1]);
        Assert.True(InboxRules.ClaimOf("just a comment").HasNoValue);
        // The marker counts only on the first line: a comment quoting a claim further down is no claim.
        Assert.True(InboxRules.ClaimOf("see this:\n" + body).HasNoValue);
    }

    // Review Focus 1: two PCs claim in the same minute; the lowest comment id wins on both, whatever order they look in.
    [Fact]
    public void Earliest_claim_wins_by_id()
    {
        var pcA = Guid.NewGuid();
        var pcB = Guid.NewGuid();
        var comments = new[]
        {
            Comment(30, "mallory", InboxRules.ClaimBody(Guid.NewGuid(), "mallory", "PCX"), "NONE"),
            Comment(35, "p", "an ordinary comment"),
            Comment(50, "p", InboxRules.ClaimBody(pcA, "p", "PC A")),
            Comment(40, "p", InboxRules.ClaimBody(pcB, "p", "PC B")),
        };

        var earliest = InboxRules.EarliestClaim(comments, "p");

        Assert.Equal(40, earliest.Value.Id);
        Assert.Equal(pcB, InboxRules.ClaimOf(earliest.Value.Body).Value);
        Assert.True(InboxRules.EarliestClaim([Comment(35, "p", "nothing")], "p").HasNoValue);
    }

    // Two PCs on one login whose private org membership reads as CONTRIBUTOR: their claims count, being under the login,
    // so both PCs rank the same claims. A stranger's untrusted claim still does not.
    [Fact]
    public void A_claim_under_the_own_login_counts_whatever_its_association()
    {
        var comments = new[]
        {
            Comment(30, "mallory", InboxRules.ClaimBody(Guid.NewGuid(), "mallory", "PCX"), "NONE"),
            Comment(40, "p", InboxRules.ClaimBody(Guid.NewGuid(), "p", "PC B"), "CONTRIBUTOR"),
            Comment(50, "p", InboxRules.ClaimBody(Guid.NewGuid(), "p", "PC A"), "CONTRIBUTOR"),
        };

        Assert.Equal(40, InboxRules.EarliestClaim(comments, "p").Value.Id);
        Assert.True(InboxRules.EarliestClaim(comments, "q").HasNoValue);
    }

    // Deskbar task 443a40f4: on a thread assigned by name (otherLogins false) a colleague's trusted claim does not count,
    // so every assignee takes it; the claims of this login's own PCs still rank as before. On an intake issue (the
    // default) the colleague's earlier claim wins.
    [Fact]
    public void Another_logins_claim_counts_only_on_an_intake_issue()
    {
        var comments = new[]
        {
            Comment(30, "colleague", InboxRules.ClaimBody(Guid.NewGuid(), "colleague", "PC Z")),
            Comment(50, "p", InboxRules.ClaimBody(Guid.NewGuid(), "p", "PC A")),
            Comment(40, "p", InboxRules.ClaimBody(Guid.NewGuid(), "p", "PC B")),
        };

        Assert.Equal(30, InboxRules.EarliestClaim(comments, "p").Value.Id);
        Assert.Equal(40, InboxRules.EarliestClaim(comments, "p", otherLogins: false).Value.Id);
        Assert.True(InboxRules.EarliestClaim([comments[0]], "p", otherLogins: false).HasNoValue);
    }

    // Review Focus 2: only the receiving side holds a thread. Asking one's own other Claude (Filed or Asked on this
    // login's task) still takes it, so a receiving session starts rather than the asker waking.
    [Fact]
    public void Decide_wakes_the_task_holding_it()
    {
        var author = Task(TaskStatus.InProgress, IssueSide.Author);
        var picked = Task(TaskStatus.WaitingOnYou, IssueSide.Picked);

        Assert.Equal(new InboxStep.Wake(author.Id), InboxRules.Decide(Thread(T), new TaskBoard([author]), new HashSet<string>()));
        Assert.Equal(new InboxStep.Wake(picked.Id), InboxRules.Decide(Thread(T), new TaskBoard([picked]), new HashSet<string>()));
        Assert.IsType<InboxStep.Take>(InboxRules.Decide(Thread(T), new TaskBoard([Task(TaskStatus.InProgress, IssueSide.Filed)]), new HashSet<string>()));
        Assert.IsType<InboxStep.Take>(InboxRules.Decide(Thread(T), new TaskBoard([Task(TaskStatus.InProgress, IssueSide.Asked)]), new HashSet<string>()));
        Assert.IsType<InboxStep.Take>(InboxRules.Decide(Thread(T), new TaskBoard([]), new HashSet<string>()));
        // Another thread on the task does not hold this one.
        Assert.IsType<InboxStep.Take>(InboxRules.Decide(Thread(T),
            new TaskBoard([Task(TaskStatus.InProgress, IssueSide.Picked, new IssueLink("o", "r", 4))]), new HashSet<string>()));
    }

    // Task issue: an open task holding its own Briefing issue is the one to wake when the thread is assigned to this login.
    [Fact]
    public void An_open_task_holding_its_briefing_issue_is_woken()
    {
        var briefing = Task(TaskStatus.InProgress, IssueSide.Briefing);

        Assert.Equal(new InboxStep.Wake(briefing.Id), InboxRules.Decide(Thread(T), new TaskBoard([briefing]), new HashSet<string>()));
    }

    [Fact]
    public void Left_alone_thread_is_skipped()
    {
        var picked = Task(TaskStatus.InProgress, IssueSide.Picked);
        Assert.IsType<InboxStep.Skip>(InboxRules.Decide(Thread(T), new TaskBoard([picked]), new HashSet<string> { Issue3.Key }));
    }

    // Review Focus 5: a closed holding task makes nothing until the thread moves after the close; then one new task.
    [Fact]
    public void Closed_holder_takes_again_only_after_new_activity()
    {
        var closed = Task(TaskStatus.Closed, IssueSide.Picked) with
        {
            StatusLog = [new StatusChange(T, TaskStatus.InProgress, TaskStatus.Closed)],
            UpdatedAt = T.AddHours(2),
        };
        var board = new TaskBoard([closed]);

        Assert.IsType<InboxStep.Skip>(InboxRules.Decide(Thread(T.AddSeconds(-1)), board, new HashSet<string>()));
        Assert.IsType<InboxStep.Skip>(InboxRules.Decide(Thread(T), board, new HashSet<string>()));
        Assert.Equal(new InboxStep.TakeAgain(closed.Id, T), InboxRules.Decide(Thread(T.AddSeconds(1)), board, new HashSet<string>()));
    }

    // A closed task with no status log (closed before the log existed) falls back on UpdatedAt, which closing stamps.
    [Fact]
    public void Closed_holder_without_a_log_uses_its_updated_time()
    {
        var closed = Task(TaskStatus.Closed, IssueSide.Author);
        var board = new TaskBoard([closed]);

        Assert.IsType<InboxStep.Skip>(InboxRules.Decide(Thread(T), board, new HashSet<string>()));
        Assert.Equal(new InboxStep.TakeAgain(closed.Id, T), InboxRules.Decide(Thread(T.AddSeconds(1)), board, new HashSet<string>()));
    }

    // An open holder wins over a closed one: the thread was taken again already, and that task hears it.
    [Fact]
    public void Open_holder_wins_over_a_closed_one()
    {
        var closed = Task(TaskStatus.Closed, IssueSide.Picked);
        var open = Task(TaskStatus.InProgress, IssueSide.Picked);
        Assert.Equal(new InboxStep.Wake(open.Id), InboxRules.Decide(Thread(T.AddDays(1)), new TaskBoard([closed, open]), new HashSet<string>()));
    }

    // Task issue spec ("A click-made task not yet started"): a task the Start a Deskbar task button made holds its thread
    // as Picked but waits for Start. A wake would start a session the link must not start, and a take would make a second
    // task, so the inbox leaves the thread alone. A closed claimed holder beside it does not turn that into a TakeAgain.
    [Fact]
    public void A_thread_held_only_by_an_unclaimed_task_is_skipped()
    {
        var clicked = Task(TaskStatus.Backlog, IssueSide.Picked) with { Unclaimed = true };
        var closed = Task(TaskStatus.Closed, IssueSide.Picked) with { StatusLog = [new StatusChange(T, TaskStatus.InProgress, TaskStatus.Closed)] };

        Assert.Equal(new InboxStep.Skip("a click-made task waits for Start"), InboxRules.Decide(Thread(T), new TaskBoard([clicked]), new HashSet<string>()));
        Assert.Equal(new InboxStep.Skip("a click-made task waits for Start"), InboxRules.Decide(Thread(T.AddDays(1)), new TaskBoard([closed, clicked]), new HashSet<string>()));
    }

    // Once Start claimed the thread (TaskService.Claimed clears the mark) the task is an ordinary holder again and wakes; an
    // open claimed holder also wins over an unclaimed one beside it.
    [Fact]
    public void A_thread_held_by_a_claimed_task_still_wakes()
    {
        var claimed = Task(TaskStatus.InProgress, IssueSide.Picked);
        var clicked = Task(TaskStatus.Backlog, IssueSide.Picked) with { Unclaimed = true, UpdatedAt = T.AddHours(1) };

        Assert.Equal(new InboxStep.Wake(claimed.Id), InboxRules.Decide(Thread(T), new TaskBoard([claimed]), new HashSet<string>()));
        Assert.Equal(new InboxStep.Wake(claimed.Id), InboxRules.Decide(Thread(T), new TaskBoard([claimed, clicked]), new HashSet<string>()));
    }

    // Review of Task 5 (controller ruling): a click-made task closed without being started does not leave its thread
    // skipped for good. It is a closed holder like any other: nothing moved since its close, skipped; assigned again after
    // it, a TakeAgain candidate, which the inbox's look then holds to a new question asked since the close.
    [Fact]
    public void A_closed_unclaimed_holder_is_like_any_closed_holder()
    {
        var closed = Task(TaskStatus.Closed, IssueSide.Picked) with
        {
            Unclaimed = true,
            StatusLog = [new StatusChange(T, TaskStatus.Backlog, TaskStatus.Closed)],
        };
        var board = new TaskBoard([closed]);

        Assert.Equal(new InboxStep.Skip("its task is closed and nothing moved on it since"), InboxRules.Decide(Thread(T), board, new HashSet<string>()));
        Assert.Equal(new InboxStep.TakeAgain(closed.Id, T), InboxRules.Decide(Thread(T.AddSeconds(1)), board, new HashSet<string>()));
    }

    // Review Focus 3: only a person's assignment hands work to a Claude.
    [Fact]
    public void Assigner_is_the_person_who_assigned_and_never_a_bot()
    {
        Assert.False(InboxRules.AssignerOf("""{"assignee":"p","assigner":"some-app","type":"Bot"}""", "p").HasValue);
        Assert.False(InboxRules.AssignerOf("""{"assignee":"p","assigner":"x[bot]","type":"User"}""", "p").HasValue);
        Assert.False(InboxRules.AssignerOf("""{"assignee":"p","assigner":"","type":"User"}""", "p").HasValue);
        Assert.Equal(Maybe.From("ann"), InboxRules.AssignerOf("""{"assignee":"p","assigner":"ann","type":"User"}""", "p"));
        Assert.False(InboxRules.AssignerOf("""{"assignee":"someone-else","assigner":"ann","type":"User"}""", "p").HasValue);
        Assert.False(InboxRules.AssignerOf("", "p").HasValue);
        // The newest assignment of the login decides: a bot re-assigning after a person does not count.
        Assert.False(InboxRules.AssignerOf("""
            {"assignee":"p","assigner":"ann","type":"User"}
            {"assignee":"P","assigner":"x[bot]","type":"Bot"}
            """, "p").HasValue);
        // And a person re-assigning after another person is the one named.
        Assert.Equal(Maybe.From("bob"), InboxRules.AssignerOf("""
            {"assignee":"p","assigner":"x[bot]","type":"Bot"}
            {"assignee":"p","assigner":"ann","type":"User"}
            {"assignee":"p","assigner":"bob","type":"User"}
            """, "p"));
    }

    // Deskbar-reports #195: on an `assigned` event GitHub's `actor` is the assignee; who assigned is `assigner`. The query
    // runs inside gh, so no test here can run it: this one holds it to the right field.
    [Fact]
    public void The_assignment_query_reads_the_assigner_and_not_the_actor()
    {
        Assert.Contains("assigner: .assigner.login, type: .assigner.type", InboxRules.AssignJq);
        Assert.DoesNotContain(".actor", InboxRules.AssignJq);
    }

    // THE HEADING OF A TASK MADE FROM A THREAD (Deskbar task a9ade916): the tracker key beside the thread's number, and the
    // people by name with their login. The names here are made up, as everywhere in this repository.
    static readonly IssueLink Pull773 = new("o", "stock", 773, IssueKind.PullRequest);

    static InboxThread Pull(string title, string author = "jdoe") =>
        new(Pull773, title, "Body", author, "MEMBER", T, false);

    static Maybe<string> Names(string login) => login switch
    {
        "jdoe" => Maybe.From("Jane Doe"),
        "rroe" => Maybe.From("Rick Roe"),
        "plain" => Maybe.From("plain"),
        _ => Maybe<string>.None,
    };

    [Fact]
    public void Heading_puts_the_tracker_key_beside_the_number_and_names_both_people()
    {
        var heading = InboxRules.Heading(Pull("WEB-728 Prepared downloads: own the file"), Names, Maybe.From("rroe"));

        Assert.Equal("WEB-728 · [stock PR #773](https://github.com/o/stock/pull/773) by Jane Doe (jdoe), "
            + "assigned to your Claude by Rick Roe (rroe).", heading);
    }

    [Fact]
    public void Heading_does_not_repeat_an_author_who_assigned_it_themselves()
    {
        var heading = InboxRules.Heading(Pull("WEB-728 Prepared downloads"), Names, Maybe.From("JDoe"));

        Assert.EndsWith(") by Jane Doe (jdoe), assigned to your Claude by them.", heading);
    }

    [Fact]
    public void Heading_without_a_key_names_or_assigner_falls_back_to_logins()
    {
        Assert.Equal("[r issue #3](https://github.com/o/r/issues/3) by asker.", InboxRules.Heading(Thread(T), null, Maybe<string>.None));
        Assert.Equal("[r issue #3](https://github.com/o/r/issues/3) by asker, assigned to your Claude by rroe.",
            InboxRules.Heading(Thread(T), null, Maybe.From("rroe")));
    }

    [Fact]
    public void Heading_with_no_author_still_names_the_assigner()
    {
        var thread = Thread(T) with { Author = "" };

        Assert.Equal("[r issue #3](https://github.com/o/r/issues/3): assigned to your Claude by Rick Roe (rroe).",
            InboxRules.Heading(thread, Names, Maybe.From("rroe")));
    }

    [Theory]
    [InlineData("WEB-728 Prepared downloads", "WEB-728")]
    [InlineData("[GPH-12] Fix the grid", "GPH-12")]
    [InlineData("Order formation [WEB-727] and [WEB-9]", "WEB-727")]
    [InlineData("Order formation for WEB-727", null)]
    [InlineData("Handle UTF-8 BOM", null)]
    [InlineData("re-run the utf-8 check", null)]
    [InlineData("Why this cache?", null)]
    public void Tracker_key_opens_the_title_or_sits_in_brackets(string title, string? key) =>
        Assert.Equal(key, InboxRules.TrackerKeyOf(title).GetValueOrDefault());

    // Deskbar task a642523f: a task made from a GitHub thread opens its title with the thread's name; d7fe85a5: the name says
    // the repository and whether it is an issue or a pull request, in place of the old "GH-773".
    [Theory]
    [InlineData("Prepared downloads", "stock PR #773 Prepared downloads")]
    [InlineData("WEB-728 Prepared downloads", "stock PR #773 WEB-728 Prepared downloads")]
    [InlineData("  Padded title ", "stock PR #773 Padded title")]
    [InlineData("GH-773 Already marked", "stock PR #773 Already marked")]
    [InlineData("stock PR #773 Named already", "stock PR #773 Named already")]
    [InlineData("GH-7730 Another thread's number", "stock PR #773 GH-7730 Another thread's number")]
    [InlineData("", "stock PR #773")]
    public void Task_title_opens_with_the_threads_name(string title, string expected) =>
        Assert.Equal(expected, InboxRules.TaskTitle(Pull(title)));

    [Fact]
    public void Person_leaves_out_a_name_that_only_repeats_the_login() =>
        Assert.Equal("plain", InboxRules.Person("plain", Names("plain")));

    [Fact]
    public void Descriptions_open_with_the_heading_then_the_body()
    {
        var thread = Pull("WEB-728 Prepared downloads");

        Assert.Equal("WEB-728 · [stock PR #773](https://github.com/o/stock/pull/773) by Jane Doe (jdoe), "
            + "assigned to your Claude by Rick Roe (rroe).\n\nBody", InboxRules.TakenDescription(thread, "rroe", Names));
        Assert.Equal("WEB-728 · [stock PR #773](https://github.com/o/stock/pull/773) by Jane Doe (jdoe).\n\nBody",
            InboxRules.ClickedDescription(thread, Names));
    }

    // Deskbar task 6fa3e0a8: the Start a Deskbar task button's head atop a pull request's description is GitHub's way back
    // to Deskbar, not the request, so a task's description leaves it out, and a body without it is kept as it was.
    [Fact]
    public void Descriptions_leave_out_the_start_buttons_head()
    {
        var head = PullRequestButtons.Marker + "\r\n[Deskbar task 1a2b3c4d](https://deskbar.app/task#x) · [![Start a Deskbar task](b)](n)\r\n\r\n";
        var thread = Pull("WEB-728 Prepared downloads") with { Body = head + "## Problem\r\nThe file is refused." };

        Assert.EndsWith("(jdoe).\n\n## Problem\r\nThe file is refused.", InboxRules.ClickedDescription(thread, Names));
        Assert.Equal("Body " + PullRequestButtons.Marker, PullRequestButtons.WithoutHead("Body " + PullRequestButtons.Marker));
    }

    [Fact]
    public async System.Threading.Tasks.Task Person_names_keep_answers_and_ask_again_after_a_failure()
    {
        var asked = new List<string>();
        var fail = true;
        var names = new PersonNames(login =>
        {
            asked.Add(login);
            return System.Threading.Tasks.Task.FromResult(login == "flaky" && fail
                ? Result.Failure<Maybe<string>>("gh timed out")
                : Result.Success(Names(login)));
        });

        await names.Learn(["jdoe", "JDOE", "nobody", "flaky", ""]);
        Assert.Equal("Jane Doe", names.Of("jdoe").GetValueOrDefault());
        Assert.False(names.Of("nobody").HasValue);
        Assert.True(names.Knows(["jdoe", "nobody", ""]));
        Assert.False(names.Knows(["flaky"]));

        fail = false;
        await names.Learn(["jdoe", "nobody", "flaky"]);
        Assert.Equal(["jdoe", "nobody", "flaky", "flaky"], asked);
    }

    // Deskbar task ee1dd4d3: on the login's main PC another machine's claim under this login from before it became main is
    // left over, not a rival; one made after, or by another login, still counts.
    [Fact]
    public void A_main_pc_skips_older_claims_of_other_machines_under_its_login_but_not_newer_or_other_logins()
    {
        var me = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var at = new DateTimeOffset(2026, 12, 13, 18, 20, 22, TimeSpan.Zero);
        var main = new MainSince(me, at.AddDays(1));
        var mine = new IssueComment(30, "p", InboxRules.ClaimBody(me, "p", "MAIN"), "u30", at.AddDays(2), "MEMBER");
        var leftover = new IssueComment(20, "p", InboxRules.ClaimBody(other, "p", "SERVER"), "u20", at, "MEMBER");
        var colleague = new IssueComment(25, "q", InboxRules.ClaimBody(other, "q", "THEIRS"), "u25", at, "MEMBER");
        var later = new IssueComment(26, "p", InboxRules.ClaimBody(other, "p", "SERVER"), "u26", at.AddDays(1.5), "MEMBER");
        var reply = new IssueComment(27, "p", "Reviewed: two findings.", "u27", at.AddHours(1), "MEMBER");

        Assert.Equal(20, InboxRules.EarliestClaim([leftover, mine], "p").Value.Id);
        Assert.Equal(30, InboxRules.EarliestClaim([leftover, mine], "p", Maybe.From(main)).Value.Id);
        Assert.Equal(25, InboxRules.EarliestClaim([leftover, colleague, mine], "p", Maybe.From(main)).Value.Id);
        Assert.Equal(26, InboxRules.EarliestClaim([leftover, later, mine], "p", Maybe.From(main)).Value.Id);
        Assert.Equal(20, InboxRules.EarliestClaim([leftover with { Created = null }, mine], "p", Maybe.From(main)).Value.Id);
        Assert.Equal(Maybe.From(at), InboxRules.LeftOverSince([leftover, colleague, mine], "p", main));
        Assert.Equal(Maybe.From(at.AddHours(1)), InboxRules.LeftOverSince([leftover, reply, mine], "p", main));
        Assert.True(InboxRules.LeftOverSince([colleague, later, mine], "p", main).HasNoValue);
    }
}
