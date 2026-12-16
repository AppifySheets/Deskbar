using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Who the other people on a task are (Deskbar task 6808d744, TaskItem.People, TaskPeople.cs): the merge and the inbox
// label, where people are read from (a take, a filing command, the comments of a look), and the file.
public sealed class TaskPeopleTests : IDisposable
{
    static readonly IssueLink Thread = new("octo-org", "briefs", 3);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    static readonly InboxPlace Nowhere = new(Maybe<Guid>.None, Maybe<string>.None);
    readonly DateTimeOffset clock = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-people-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    static TaskPerson P(string login, string? name = null) => new(login, name is null ? Maybe<string>.None : Maybe.From(name));

    static Maybe<string> Names(string login) => login switch
    {
        "dana" => Maybe.From("Dana Scully"),
        "lika" => Maybe.From("Lika Sagharadze"),
        _ => Maybe<string>.None,
    };

    // --- the rules ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_merge_appends_new_logins_once_and_names_a_known_one_without_changing_its_place()
    {
        IReadOnlyList<TaskPerson> known = [P("dana"), P("lika", "Lika Sagharadze")];

        var merged = TaskPeople.With(known, [P("DANA", "Dana Scully"), P("mulder"), P("lika", "Someone Else")]);

        Assert.Equal(["dana", "lika", "mulder"], merged.Select(p => p.Login));
        Assert.Equal("Dana Scully", merged[0].Shown);
        // A name already known is never replaced.
        Assert.Equal("Lika Sagharadze", merged[1].Shown);
    }

    [Fact]
    public void A_merge_that_brings_nothing_new_returns_the_same_list()
    {
        IReadOnlyList<TaskPerson> known = [P("dana", "Dana Scully")];

        Assert.Same(known, TaskPeople.With(known, [P("dana"), P("Dana", "Other"), P("not a login")]));
    }

    [Fact]
    public void A_name_that_only_repeats_the_login_or_is_blank_is_no_name()
    {
        Assert.True(P("dana", "  ").Name.HasNoValue);
        Assert.True(P("dana", "DANA").Name.HasNoValue);
        Assert.Equal("dana", P("dana", "").Shown);
    }

    [Fact]
    public void The_label_names_one_person_whole_two_by_first_names_and_more_with_a_count()
    {
        Assert.Equal("", TaskPeople.Label([]));
        Assert.Equal("Dana Scully", TaskPeople.Label([P("dana", "Dana Scully")]));
        Assert.Equal("Dana, mulder", TaskPeople.Label([P("dana", "Dana Scully"), P("mulder")]));
        Assert.Equal("Dana +2", TaskPeople.Label([P("dana", "Dana Scully"), P("mulder"), P("lika")]));
    }

    [Fact]
    public void A_take_names_the_author_and_the_assigner_once_and_never_this_login()
    {
        Assert.Equal(["Dana Scully (dana)", "Lika Sagharadze (lika)"],
            TaskPeople.OfTake("dana", Maybe.From("lika"), Maybe.From("petre"), Names).Select(p => p.Full));
        Assert.Equal(["Dana Scully (dana)"], TaskPeople.OfTake("dana", Maybe.From("Dana"), Maybe<string>.None, Names).Select(p => p.Full));
        Assert.Equal(["lika"], TaskPeople.OfTake("Petre", Maybe.From("lika"), Maybe.From("petre"), null).Select(p => p.Full));
    }

    [Fact]
    public void A_look_names_the_author_the_assignees_and_the_commenters_but_never_this_login_or_bots()
    {
        var facts = new IssueFacts(false, "",
        [
            new IssueComment(1, "dana", "Can you look?", "https://example.test/c1"),
            new IssueComment(2, "petre", "On it.", "https://example.test/c2"),
            new IssueComment(3, "ci[bot]", "Build passed.", "https://example.test/c3", Bot: true),
            new IssueComment(4, "Dana", "Thanks.", "https://example.test/c4"),
        ], Reviews: [new IssueComment(5, "mulder", "", "https://example.test/r5", Review: "APPROVED")])
        {
            Author = "lika",
            Assignees = ["petre", "skinner"],
        };

        Assert.Equal(["lika", "skinner", "dana", "mulder"], TaskPeople.OfLook(facts, "PETRE").Select(p => p.Login));
    }

    [Fact]
    public void The_look_reads_the_threads_author_and_assignees_and_a_bot_author_as_none()
    {
        var facts = TaskIssues.Parse("""{"state":"open","user":{"login":"lika","type":"User"},"assignees":[{"login":"petre"},{"login":"dana"}]}""", "").Value;
        Assert.Equal("lika", facts.Author);
        Assert.Equal(["petre", "dana"], facts.Assignees);

        Assert.Equal("", TaskIssues.Parse("""{"state":"open","user":{"login":"renovate[bot]","type":"Bot"}}""", "").Value.Author);
    }

    [Fact]
    public void A_look_takes_this_login_off_a_task_that_stored_it()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var task = service.TakeClicked(new InboxThread(Thread, "My own", "", "petre", "OWNER", clock, false), Nowhere, Free, unclaimed: false).Value;
        Assert.Equal(["petre"], task.People.Select(p => p.Login));

        service.IssueLooked(task.Id, Thread, new IssueFacts(false, "", []) { Author = "petre" }, "petre");

        Assert.Empty(service.Board.Tasks.Single().People);
    }

    // --- the service and the file -------------------------------------------------------------------------------------

    [Fact]
    public void A_take_puts_its_people_on_the_task_and_they_survive_a_save()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);

        var task = service.TakeThread(new InboxThread(Thread, "Prepared downloads", "", "dana", "MEMBER", clock, false), "lika",
            Nowhere, Free, nameOf: Names, me: Maybe.From("petre")).Value;

        Assert.Equal(["Dana Scully (dana)", "Lika Sagharadze (lika)"], task.People.Select(p => p.Full));
        Assert.Equal(["Dana Scully (dana)", "Lika Sagharadze (lika)"], store.Load().Value.Tasks.Single().People.Select(p => p.Full));
    }

    [Fact]
    public void A_look_at_a_thread_with_others_adds_who_wrote_and_the_namer_fills_in_a_name()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Asked Dana", Free).Value.Id;
        Assert.True(service.AddIssue(id, Thread, IssueSide.Filed).IsSuccess);

        service.IssueLooked(id, Thread, new IssueFacts(false, "", [new IssueComment(7, "dana", "Done.", "https://example.test/c7")]), "petre");
        Assert.Equal(["dana"], service.Board.Tasks.Single().People.Select(p => p.Full));

        service.NamePerson("Dana", "Dana Scully");
        Assert.Equal(["Dana Scully (dana)"], service.Board.Tasks.Single().People.Select(p => p.Full));
    }

    [Fact]
    public void A_look_at_the_tasks_own_pull_request_adds_nobody()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Own work", Free).Value.Id;
        var pull = new IssueLink("octo-org", "briefs", 9, IssueKind.PullRequest);
        Assert.True(service.AddIssue(id, pull, IssueSide.Author).IsSuccess);

        service.IssueLooked(id, pull, new IssueFacts(false, "", [new IssueComment(7, "reviewer", "LGTM", "https://example.test/c7")]), "petre");

        Assert.Empty(service.Board.Tasks.Single().People);
    }

    [Fact]
    public void A_damaged_people_entry_is_dropped_and_the_rest_read()
    {
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid();
        File.WriteAllText(Path.Combine(dir, "tasks.json"),
            $$"""{"version":2,"tasks":[{"id":"{{id}}","title":"t","status":"Backlog","created":"2026-11-25T10:00:00Z","updatedAt":"2026-11-25T10:00:00Z","people":["dana=Dana Scully","not a login","lika",3]}]}""");

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess);
        Assert.Equal(["Dana Scully (dana)", "lika"], loaded.Value.Tasks.Single().People.Select(p => p.Full));
    }
}
