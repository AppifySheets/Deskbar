using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// The server side of hosted sessions that is pure (remote sessions step 3, plan PR B): where a start's clone is
// (HostedClones), the records and their rules (HostedBook), and the two messages on the wire.
public class HostedTests
{
    const string Root = @"D:\work";
    static readonly HostedFolder Deskbar = new(@"repos\Deskbar", "git@github.com:AppifySheets/Deskbar.git", null);
    static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    static Result<HostedClones.Plan> Resolve(HostedFolder folder, IReadOnlyCollection<HostedClones.Clone> clones, params string[] taken) =>
        HostedClones.Resolve(Root, folder, clones, p => taken.Contains(p, StringComparer.OrdinalIgnoreCase));

    // ---- origins ----

    [Theory]
    [InlineData("https://github.com/AppifySheets/Deskbar")]
    [InlineData("https://github.com/AppifySheets/Deskbar.git")]
    [InlineData("git@github.com:AppifySheets/Deskbar.git")]
    [InlineData("ssh://git@github.com/AppifySheets/Deskbar")]
    public void Every_form_of_one_repo_reads_the_same(string url) =>
        Assert.Equal("appifysheets/deskbar", GitOrigin.RepoOfUrl(url).GetValueOrDefault());

    [Fact]
    public void A_repo_that_is_not_on_github_is_refused() =>
        Assert.True(Resolve(Deskbar with { Origin = "https://gitlab.com/o/r.git" }, []).IsFailure);

    // ---- where the clone is ----

    [Fact]
    public void The_clone_at_the_same_relative_path_is_used()
    {
        var plan = Resolve(Deskbar, [new(@"D:\work\other\Deskbar", "appifysheets/deskbar"), new(@"D:\work\repos\Deskbar", "appifysheets/deskbar")]).Value;

        Assert.Equal(@"D:\work\repos\Deskbar", plan.CloneFolder);
        Assert.False(plan.CloneFirst);
        Assert.True(plan.Worktree.HasNoValue);
    }

    [Fact]
    public void Another_clone_of_the_repo_is_used_when_the_path_holds_none()
    {
        var plan = Resolve(Deskbar, [new(@"D:\work\other\Deskbar", "appifysheets/deskbar")]).Value;

        Assert.Equal(@"D:\work\other\Deskbar", plan.CloneFolder);
        Assert.False(plan.CloneFirst);
    }

    [Fact]
    public void With_no_clone_it_clones_into_the_relative_path_over_https()
    {
        var plan = Resolve(Deskbar, [new(@"D:\work\x", "someone/else")]).Value;

        Assert.Equal(@"D:\work\repos\Deskbar", plan.CloneFolder);
        Assert.True(plan.CloneFirst);
        Assert.Equal("https://github.com/appifysheets/deskbar.git", plan.CloneUrl);
    }

    [Fact]
    public void A_taken_relative_path_or_none_clones_under_owner_and_repo()
    {
        Assert.Equal(@"D:\work\appifysheets\deskbar", Resolve(Deskbar, [], @"D:\work\repos\Deskbar").Value.CloneFolder);
        Assert.Equal(@"D:\work\appifysheets\deskbar", Resolve(Deskbar with { Relative = null }, []).Value.CloneFolder);
    }

    [Fact]
    public void With_both_places_taken_it_is_refused() =>
        Assert.True(Resolve(Deskbar, [], @"D:\work\repos\Deskbar", @"D:\work\appifysheets\deskbar").IsFailure);

    [Theory]
    [InlineData(@"..\escape")]
    [InlineData(@"repos\..\..\escape")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"\\server\share")]
    [InlineData(@"repos\a:b")]
    public void A_relative_path_that_leaves_the_root_is_refused(string relative) =>
        Assert.True(Resolve(Deskbar with { Relative = relative }, []).IsFailure);

    [Fact]
    public void A_repo_named_dot_dot_is_refused() =>
        Assert.True(Resolve(Deskbar with { Relative = null, Origin = "https://github.com/../x" }, []).IsFailure);

    [Fact]
    public void A_branch_gets_a_worktree_inside_the_clone()
    {
        var plan = Resolve(Deskbar with { Branch = "feature/remote-hosting" }, []).Value;

        Assert.Equal(("feature/remote-hosting", @"D:\work\repos\Deskbar\.claude\worktrees\remote-feature+remote-hosting"), plan.Worktree.Value);
    }

    [Theory]
    [InlineData("-upload-pack=evil")]
    [InlineData("a..b")]
    [InlineData("a b")]
    [InlineData("x.lock")]
    [InlineData("")]
    public void A_branch_git_could_misread_is_refused(string branch) =>
        Assert.True(Resolve(Deskbar with { Branch = branch }, []).IsFailure);

    // ---- the records ----

    static HostedSession Session(Guid task, string state, string? shortId = null, string? sessionId = null, DateTimeOffset? since = null) =>
        new(task, state, shortId, sessionId, @"D:\work\repos\Deskbar", "A task", null, since ?? T0);

    [Fact]
    public void A_start_is_wanted_only_without_a_live_record()
    {
        var a = Guid.NewGuid();

        Assert.True(HostedBook.Empty.WantsStart(a));
        Assert.False(HostedBook.Empty.With(Session(a, HostedState.Starting)).WantsStart(a));
        Assert.False(HostedBook.Empty.With(Session(a, HostedState.Running)).WantsStart(a));
        Assert.True(HostedBook.Empty.With(Session(a, HostedState.Ended)).WantsStart(a));
        Assert.True(HostedBook.Empty.With(Session(a, HostedState.Refused)).WantsStart(a));
    }

    [Fact]
    public void A_new_start_replaces_the_old_record()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Ended)).With(Session(a, HostedState.Starting));

        Assert.Equal(HostedState.Starting, Assert.Single(book.Sessions).State);
    }

    [Fact]
    public void A_session_is_known_by_its_ids_and_by_a_full_id_starting_with_its_short_id()
    {
        var book = HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Running, shortId: "abcd1234"));

        Assert.True(book.IsHosted(null, "abcd1234"));
        Assert.True(book.IsHosted("abcd1234-1111-2222-3333-444444444444", null));
        Assert.False(book.IsHosted("ffff0000-1111-2222-3333-444444444444", "ffff0000"));
        // An ended session is not held back from anything any more.
        Assert.False(HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Ended, shortId: "abcd1234")).IsHosted(null, "abcd1234"));
    }

    [Fact]
    public void A_poll_fills_in_the_session_id_and_busy_state()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234"))
            .Seen([("abcd1234", "abcd1234-full", true)], T0.AddSeconds(15));

        var s = Assert.Single(book.Sessions);
        Assert.Equal("abcd1234-full", s.SessionId);
        Assert.True(s.Busy);
    }

    [Fact]
    public void A_running_session_missing_past_the_lag_has_ended_and_its_row_stays()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234"));

        Assert.Equal(HostedState.Running, book.Seen([], T0.AddSeconds(30)).Sessions[0].State);
        var ended = book.Seen([], T0 + HostedBook.ListLag + TimeSpan.FromSeconds(1));
        Assert.Equal(HostedState.Ended, ended.Sessions[0].State);
        Assert.Equal(HostedState.Ended, Assert.Single(ended.Rows().Rows).State);
        // And is dropped a day later.
        Assert.Empty(ended.Seen([], T0 + HostedBook.ListLag + HostedBook.KeepEnded + TimeSpan.FromMinutes(1)).Sessions);
    }

    [Fact]
    public void A_start_stuck_past_its_limit_is_refused()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Starting)).Seen([], T0 + HostedBook.StartLimit + TimeSpan.FromSeconds(1));

        Assert.Equal(HostedState.Refused, book.Sessions[0].State);
        Assert.NotNull(book.Sessions[0].Problem);
    }

    [Fact]
    public void The_book_survives_its_file()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var book = HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Running, "abcd1234", "abcd1234-full") with { Busy = true });

        Assert.Equal(book, JsonSerializer.Deserialize<HostedBook>(JsonSerializer.Serialize(book, options), options));
    }

    // ---- the wire ----

    [Fact]
    public void Start_and_rows_survive_the_wire()
    {
        LinkMessage start = new StartHosted(Guid.NewGuid(), "A task", Deskbar with { Branch = "main" }, ["--bg", "--model", "opus", "hi"], "briefing", "record");
        LinkMessage rows = new HostedRows([new HostedRow(Guid.NewGuid(), HostedState.Running, "abcd1234", null, false, null, T0)]);

        Assert.Equal(start, LinkJson.Read(LinkJson.Write(start)).Value);
        Assert.Equal(rows, LinkJson.Read(LinkJson.Write(rows)).Value);
    }
}
