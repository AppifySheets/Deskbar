using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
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
        HostedClones.Resolve(Root, folder, clones, p => taken.Contains(p, StringComparer.OrdinalIgnoreCase), HostPaths.Windows(p => p));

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

    [WindowsFact]
    public void The_clone_at_the_same_relative_path_is_used()
    {
        var plan = Resolve(Deskbar, [new(@"D:\work\other\Deskbar", "appifysheets/deskbar"), new(@"D:\work\repos\Deskbar", "appifysheets/deskbar")]).Value;

        Assert.Equal(@"D:\work\repos\Deskbar", plan.CloneFolder);
        Assert.False(plan.CloneFirst);
        Assert.True(plan.Worktree.HasNoValue);
    }

    [WindowsFact]
    public void Another_clone_of_the_repo_is_used_when_the_path_holds_none()
    {
        var plan = Resolve(Deskbar, [new(@"D:\work\other\Deskbar", "appifysheets/deskbar")]).Value;

        Assert.Equal(@"D:\work\other\Deskbar", plan.CloneFolder);
        Assert.False(plan.CloneFirst);
    }

    [WindowsFact]
    public void With_no_clone_it_clones_into_the_relative_path_over_https()
    {
        var plan = Resolve(Deskbar, [new(@"D:\work\x", "someone/else")]).Value;

        Assert.Equal(@"D:\work\repos\Deskbar", plan.CloneFolder);
        Assert.True(plan.CloneFirst);
        Assert.Equal("https://github.com/appifysheets/deskbar.git", plan.CloneUrl);
    }

    [WindowsFact]
    public void A_taken_relative_path_or_none_clones_under_owner_and_repo()
    {
        Assert.Equal(@"D:\work\appifysheets\deskbar", Resolve(Deskbar, [], @"D:\work\repos\Deskbar").Value.CloneFolder);
        Assert.Equal(@"D:\work\appifysheets\deskbar", Resolve(Deskbar with { Relative = null }, []).Value.CloneFolder);
    }

    [WindowsFact]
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

    [WindowsFact]
    public void A_branch_gets_a_worktree_inside_the_clone()
    {
        var plan = Resolve(Deskbar with { Branch = "feature/remote-hosting" }, []).Value;

        Assert.Equal(("feature/remote-hosting", @"D:\work\repos\Deskbar\.claude\worktrees\remote-feature+remote-hosting"), plan.Worktree.Value);
    }

    // Task 12bb31f2: a fresh start from the client's main checkout gets a detached worktree of the task's own, so two such
    // starts of one repo do not wait on the one shared remote-main folder.
    [WindowsFact]
    public void A_fresh_start_gets_a_detached_worktree_of_its_own()
    {
        var task = Guid.Parse("12bb31f2-d40a-476b-9fb1-9cd0531478c0");
        var plan = HostedClones.ForFreshStart(Resolve(Deskbar with { Branch = "main", Fresh = true }, []).Value, task);

        Assert.True(plan.Detached);
        Assert.Equal(("main", @"D:\work\repos\Deskbar\.claude\worktrees\remote-main-12bb31f2"), plan.Worktree.Value);
    }

    [WindowsFact]
    public void A_plan_without_a_worktree_is_not_made_fresh()
    {
        var plan = Resolve(Deskbar, []).Value;

        Assert.Equal(plan, HostedClones.ForFreshStart(plan, Guid.NewGuid()));
    }

    // Review of PR 1209, finding 2: a re-start of the task in its own fresh folder is never refused for what its session
    // left there. Nothing origin lacks: brought up to the default branch. Its own unpushed work: used as it stands.
    [Fact]
    public void A_re_start_in_the_fresh_folder_brings_it_up_or_keeps_its_work()
    {
        const string folder = @"D:\work\repos\Deskbar\.claude\worktrees\remote-main-12bb31f2";

        Assert.True(HostedClones.FreshReuseOf(folder, new SessionMove.WorkFacts(false, 0)).BringUp);
        var dirty = HostedClones.FreshReuseOf(folder, new SessionMove.WorkFacts(true, 0));
        Assert.False(dirty.BringUp);
        Assert.Contains("uncommitted", dirty.Why);
        var ahead = HostedClones.FreshReuseOf(folder, new SessionMove.WorkFacts(false, 2));
        Assert.False(ahead.BringUp);
        Assert.Contains("2 commits", ahead.Why);
        Assert.False(HostedClones.FreshReuseOf(folder, new SessionMove.WorkFacts(false, Maybe<int>.None) { Problem = "boom" }).BringUp);
    }

    // The record keeps the flag across a restart of the server's Deskbar, so its folder is still known as removable.
    [Fact]
    public void A_fresh_record_survives_the_book_file()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var book = HostedBook.Empty.With(new HostedSession(Guid.NewGuid(), HostedState.Ended, "abc", null, @"D:\x", "t", null, T0) { Fresh = true });

        Assert.True(JsonSerializer.Deserialize<HostedBook>(JsonSerializer.Serialize(book, options), options)!.Sessions[0].Fresh);
    }

    // The flag travels on the wire, and a start from an older client (no flag) reads as not fresh.
    [Fact]
    public void The_fresh_flag_survives_the_wire_and_defaults_to_false()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var fresh = Deskbar with { Branch = "main", Fresh = true };

        Assert.Equal(fresh, JsonSerializer.Deserialize<HostedFolder>(JsonSerializer.Serialize(fresh, options), options));
        Assert.False(JsonSerializer.Deserialize<HostedFolder>("""{"relative":null,"origin":"https://github.com/o/r","branch":"main"}""", options)!.Fresh);
    }

    [Theory]
    [InlineData("-upload-pack=evil")]
    [InlineData("a..b")]
    [InlineData("a b")]
    [InlineData("x.lock")]
    [InlineData("")]
    public void A_branch_git_could_misread_is_refused(string branch) =>
        Assert.True(Resolve(Deskbar with { Branch = branch }, []).IsFailure);

    // ---- where the clone is, on a Linux server (HostPaths.Posix: folders are compared by ordinal) ----

    static Result<HostedClones.Plan> ResolvePosix(HostedFolder folder, IReadOnlyCollection<HostedClones.Clone> clones, params string[] taken) =>
        HostedClones.Resolve("/home/u/work", folder, clones, p => taken.Contains(p, StringComparer.Ordinal), HostPaths.Posix);

    [PosixFact]
    public void On_linux_the_client_relative_path_lands_under_the_root_with_slashes()
    {
        var plan = ResolvePosix(Deskbar with { Branch = "feature/x" }, []).Value;

        Assert.Equal("/home/u/work/repos/Deskbar", plan.CloneFolder);
        Assert.Equal("/home/u/work/repos/Deskbar/.claude/worktrees/remote-feature+x", plan.Worktree.Value.Folder);
    }

    [PosixFact]
    public void On_linux_a_clone_differing_only_in_case_is_not_the_one_at_the_path()
    {
        // The relative path names /home/u/work/repos/Deskbar. Windows' rule would take .../repos/deskbar as that folder; on
        // Linux it is another folder, so there is no exact match and the first clone of the repo in order is used.
        var plan = ResolvePosix(Deskbar, [new("/home/u/work/repos/deskbar", "appifysheets/deskbar"), new("/home/u/work/aaa/Deskbar", "appifysheets/deskbar")]).Value;

        Assert.Equal("/home/u/work/aaa/Deskbar", plan.CloneFolder);
        Assert.False(plan.CloneFirst);
    }

    [PosixFact]
    public void On_linux_the_same_path_is_found_exactly()
    {
        var plan = ResolvePosix(Deskbar, [new("/home/u/work/a/Deskbar", "appifysheets/deskbar"), new("/home/u/work/repos/Deskbar/", "appifysheets/deskbar")]).Value;

        Assert.Equal("/home/u/work/repos/Deskbar/", plan.CloneFolder);
    }

    [PosixFact]
    public void On_linux_a_taken_path_falls_back_to_owner_and_repo() =>
        Assert.Equal("/home/u/work/appifysheets/deskbar", ResolvePosix(Deskbar, [], "/home/u/work/repos/Deskbar").Value.CloneFolder);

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
        // An ended session that is listed again is still not this PC's to adopt.
        Assert.True(HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Ended, shortId: "abcd1234")).IsHosted(null, "abcd1234"));
    }

    [Fact]
    public void A_poll_fills_in_the_session_id_and_busy_state()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234"))
            .Seen([new("abcd1234", "abcd1234-full", true, true)], T0.AddSeconds(15));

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
        // Still kept two days later, so a comment can still resume it there (Deskbar task a72cc5e5: the three tasks whose
        // sessions ended on a Friday were out of reach by the Monday), and dropped a week later.
        var endedAt = ended.Sessions[0].Since;
        Assert.Equal(HostedState.Ended, Assert.Single(ended.Seen([], endedAt + TimeSpan.FromDays(2)).Sessions).State);
        Assert.Empty(ended.Seen([], endedAt + HostedBook.KeepEndedRecord + TimeSpan.FromMinutes(1)).Sessions);
    }

    // A refused start has nothing a comment could resume, so its record still goes a day later (HostedBook.KeptFor).
    [Fact]
    public void A_refused_record_is_dropped_a_day_later()
    {
        var a = Guid.NewGuid();
        var refused = HostedBook.Empty.With(Session(a, HostedState.Refused));

        Assert.Single(refused.Seen([], T0 + HostedBook.KeepEnded - TimeSpan.FromMinutes(1)).Sessions);
        Assert.Empty(refused.Seen([], T0 + HostedBook.KeepEnded + TimeSpan.FromMinutes(1)).Sessions);
    }

    // A listed row without a process is a session whose process is gone: ended at once. Listed with one again (a
    // resume), it runs again.
    [Fact]
    public void The_process_decides_running_and_ended()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234"));

        var ended = book.Seen([new("abcd1234", "abcd1234-full", false, false)], T0.AddSeconds(15));
        Assert.Equal(HostedState.Ended, ended.Sessions[0].State);
        Assert.Equal(HostedState.Running, ended.Seen([new("abcd1234", "abcd1234-full", true, true)], T0.AddSeconds(30)).Sessions[0].State);
        // A finished record whose session is still listed is kept past KeepEnded, so the keeper keeps leaving it alone.
        Assert.Single(ended.Seen([new("abcd1234", "abcd1234-full", false, false)], T0 + HostedBook.KeepEnded + TimeSpan.FromHours(1)).Sessions);
    }

    // Deskbar task e88e67d0 (report #93): a resumed session is listed with no process until its new process shows. It
    // stays running for ResumeGrace, runs on once listed with a process, and ends as before after that.
    [Fact]
    public void A_resume_coming_up_is_not_ended_by_its_row_without_a_process()
    {
        var book = HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Running, shortId: "abcd1234") with { Resumed = true });
        ListedSession noProcess = new("abcd1234", "abcd1234-full", false, false);

        var coming = book.Seen([noProcess], T0.AddSeconds(15));
        Assert.Equal(HostedState.Running, coming.Sessions[0].State);

        // Past the grace with still no process: it ended.
        Assert.Equal(HostedState.Ended, book.Seen([noProcess], T0 + HostedBook.ResumeGrace + TimeSpan.FromSeconds(1)).Sessions[0].State);

        // Once it ran with a process, a row without one is an end at once, grace or not.
        var ran = coming.Seen([new("abcd1234", "abcd1234-full", false, true)], T0.AddSeconds(30));
        Assert.Equal(HostedState.Running, ran.Sessions[0].State);
        Assert.Equal(HostedState.Ended, ran.Seen([noProcess], T0.AddSeconds(45)).Sessions[0].State);
    }

    // Deskbar-reports #121 (IT-PC094, 2026-12-15): a comment resumed an ended hosted session, its SessionStart put it back on
    // its task on the client, and the next poll, which listed the resumed session with no process yet, kept the record
    // ended, so the client ended the entry again and the session's task commands were refused. The SessionStart itself
    // now brings the record back as a resume coming up, which the rows then report as running.
    [Fact]
    public void A_session_start_of_an_ended_record_runs_it_again_as_a_resume()
    {
        var a = Guid.NewGuid();
        var ended = HostedBook.Empty.With(Session(a, HostedState.Ended, shortId: "abcd1234", sessionId: "abcd1234-full")
            with { LastListed = T0.AddMinutes(-5), EndedByAct = T0.AddMinutes(-1) });
        var at = T0.AddSeconds(10);

        var again = ended.StartedAgain("abcd1234-full", at);
        var record = again.Sessions[0];
        Assert.Equal(HostedState.Running, record.State);
        Assert.True(record.Resumed);
        Assert.Null(record.LastListed);
        Assert.Null(record.EndedByAct);
        Assert.Equal(at, record.Since);

        // The poll right after lists it with no process (its new process is still coming up): it stays running.
        ListedSession noProcess = new("abcd1234", "abcd1234-full", false, false);
        Assert.Equal(HostedState.Running, again.Seen([noProcess], at.AddSeconds(15)).Sessions[0].State);
        // A list read before the hook does not speak for it either, even one handled past the grace.
        Assert.Equal(HostedState.Running,
            again.Seen([noProcess], at + HostedBook.ResumeGrace + TimeSpan.FromSeconds(1), readAt: at.AddSeconds(-5)).Sessions[0].State);
        // Still no process past the grace: it ended after all.
        Assert.Equal(HostedState.Ended, again.Seen([noProcess], at + HostedBook.ResumeGrace + TimeSpan.FromSeconds(1)).Sessions[0].State);
    }

    // An End or Leave act killed the session a moment ago: a SessionStart now is the killed process's, already on its way,
    // and must not hold the task's record running for ResumeGrace (review of the fix). After ActSettle it revives as any.
    [Fact]
    public void A_session_start_just_after_an_end_act_leaves_the_record_ended()
    {
        var a = Guid.NewGuid();
        var running = Session(a, HostedState.Running, shortId: "abcd1234", sessionId: "abcd1234-full");
        var ended = HostedBook.Empty.With(running).EndedByAct(a, running, T0);

        Assert.Equal(ended, ended.StartedAgain("abcd1234-full", T0.AddSeconds(5)));
        Assert.Equal(HostedState.Running, ended.StartedAgain("abcd1234-full", T0 + HostedBook.ActSettle + TimeSpan.FromSeconds(1)).Sessions[0].State);
    }

    // Deskbar task 5d29f42c: a /clear gives the conversation a new id in the same job. The record follows it at once, and a
    // list read before the /clear does not put the old id back.
    [Fact]
    public void A_cleared_jobs_record_follows_the_new_conversation()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234", sessionId: "abcd1234-full"));
        var at = T0.AddSeconds(10);

        var cleared = book.Cleared("abcd1234", "ffff0000-new", at);

        Assert.Equal(a, cleared.TaskOf("ffff0000-new").Value);
        Assert.Equal("ffff0000-new",
            cleared.Seen([new("abcd1234", "abcd1234-full", false, true)], at.AddSeconds(2), readAt: at.AddSeconds(-1)).Sessions[0].SessionId);
        Assert.Equal(cleared, cleared.Cleared("abcd1234", "ffff0000-new", at.AddSeconds(5)));
        Assert.Equal(book, book.Cleared("99999999", "ffff0000-new", at));
    }

    // Only an ended record of that very session changes; its short id names it too, as a hook carries the full id.
    [Fact]
    public void A_session_start_leaves_running_and_other_records_alone()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var running = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234", sessionId: "abcd1234-full"));
        Assert.Equal(running, running.StartedAgain("abcd1234-full", T0.AddSeconds(10)));

        var other = HostedBook.Empty.With(Session(b, HostedState.Ended, shortId: "ffff0000"));
        Assert.Equal(other, other.StartedAgain("abcd1234-full", T0.AddSeconds(10)));

        var byShortId = HostedBook.Empty.With(Session(a, HostedState.Ended, shortId: "abcd1234")).StartedAgain("abcd1234-full", T0.AddSeconds(10));
        Assert.Equal(HostedState.Running, byShortId.Sessions[0].State);
        Assert.Equal("abcd1234-full", byShortId.Sessions[0].SessionId);
    }

    // Deskbar task 38c80a1e (IT-PC094, 2026-12-13): a list read just before a start finished reached the book only after
    // a two-minute jam of the UI thread. The session is not in it, and past ListLag by the clock, yet the record must not
    // end: the list is older than the record. A list read after the start still ends it as before.
    [Fact]
    public void A_list_read_before_the_record_began_does_not_end_it()
    {
        var started = T0;
        var book = HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Running, shortId: "abcd1234", since: started));
        var handledLate = started + HostedBook.ListLag + TimeSpan.FromSeconds(10);
        var readBefore = started.AddSeconds(-5);

        // Missing from it: no end.
        Assert.Equal(HostedState.Running, book.Seen([], handledLate, readAt: readBefore).Sessions[0].State);
        // Listed in it with no process: no end either, and the record is left exactly as it was.
        var stale = book.Seen([new("abcd1234", "abcd1234-full", false, false)], handledLate, readAt: readBefore);
        Assert.Equal(book.Sessions[0], stale.Sessions[0]);

        // Missing from a list read after the start, but not yet for ListLag as of that read: still running.
        Assert.Equal(HostedState.Running, book.Seen([], handledLate, readAt: started.AddSeconds(30)).Sessions[0].State);
        // Missing for ListLag as of the read: ended.
        Assert.Equal(HostedState.Ended, book.Seen([], handledLate, readAt: started + HostedBook.ListLag + TimeSpan.FromSeconds(1)).Sessions[0].State);
        // Listed with no process in a list read after the start: ended at once, as The_process_decides_running_and_ended.
        Assert.Equal(HostedState.Ended, book.Seen([new("abcd1234", "abcd1234-full", false, false)], handledLate, readAt: started.AddSeconds(15)).Sessions[0].State);
    }

    // Deskbar task e88e67d0 (bug 2): an End act ends the record at once, so a new start is wanted; a poll read before the
    // kill does not bring it back, and only the running record the act was checked against is ended.
    [Fact]
    public void An_end_act_ends_the_record_at_once()
    {
        var a = Guid.NewGuid();
        var running = Session(a, HostedState.Running, shortId: "abcd1234", sessionId: "abcd1234-full");
        var book = HostedBook.Empty.With(running);

        var ended = book.EndedByAct(a, running, T0.AddSeconds(10));
        Assert.Equal(HostedState.Ended, ended.Sessions[0].State);
        Assert.True(ended.WantsStart(a));
        Assert.Equal(HostedState.Ended, ended.Seen([new("abcd1234", "abcd1234-full", false, true)], T0.AddSeconds(12)).Sessions[0].State);
        // Later, a process is a resume again.
        Assert.Equal(HostedState.Running, ended.Seen([new("abcd1234", "abcd1234-full", false, true)], T0.AddMinutes(1)).Sessions[0].State);
        // Another record (a start since) is left alone.
        Assert.Equal(book, book.EndedByAct(a, running with { Since = T0.AddSeconds(1) }, T0.AddSeconds(10)));
    }

    // Deskbar task e88e67d0: a resume of a job the server already has runs bare, so it keeps its id.
    [Fact]
    public void A_known_job_resumes_without_flags()
    {
        var bare = SessionMove.KnownJobResume(SessionMove.ResumeArguments("abcd1234-full", "carry on", "opus"));
        Assert.Equal(["--bg", "--resume", "abcd1234-full", "carry on"], bare.Value);
        Assert.True(SessionMove.KnownJobResume(["--bg", "--model", "opus", "start here"]).HasNoValue);
    }

    // Deskbar task d077ef48: a session stuck at its start (unapproved .mcp.json servers) is listed with no process, but its
    // process runs and it waits on a question; it stays running with the waiting problem until it gets a process.
    [Fact]
    public void A_session_waiting_at_its_start_stays_running_with_the_question_as_its_problem()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234"));
        ListedSession noProcess = new("abcd1234", "abcd1234-full", false, false);

        var waiting = book.Seen([noProcess], T0.AddSeconds(15), (_, _) => true);
        var s = Assert.Single(waiting.Sessions);
        Assert.Equal(HostedState.Running, s.State);
        Assert.Equal("abcd1234-full", s.SessionId);
        Assert.True(HostedBook.Waits(s.Problem));
        Assert.True(WaitingAtStart.Says(s.Problem!));
        Assert.Equal(T0, s.Since);

        // Answered: it gets a process, and the problem goes.
        var running = waiting.Seen([new("abcd1234", "abcd1234-full", false, true)], T0.AddSeconds(30), (_, _) => false);
        Assert.Equal(HostedState.Running, running.Sessions[0].State);
        Assert.Null(running.Sessions[0].Problem);

        // No longer waiting and still no process (its job finished): it ends, and the waiting problem does not linger.
        var ended = waiting.Seen([noProcess], T0.AddSeconds(30), (_, _) => false);
        Assert.Equal(HostedState.Ended, ended.Sessions[0].State);
        Assert.Null(ended.Sessions[0].Problem);
    }

    // A record an older version ended while its session waited comes back as running once the rule sees it waiting.
    [Fact]
    public void An_ended_record_whose_session_waits_at_its_start_runs_again()
    {
        var book = HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Ended, shortId: "abcd1234"));

        var back = book.Seen([new("abcd1234", "abcd1234-full", false, false)], T0.AddMinutes(5), (_, _) => true);

        Assert.Equal(HostedState.Running, back.Sessions[0].State);
        Assert.Equal(T0.AddMinutes(5), back.Sessions[0].Since);
        Assert.True(HostedBook.Waits(back.Sessions[0].Problem));
    }

    [Theory]
    // A job record mid-way, no transcript, begun an hour ago: waiting.
    [InlineData("working", false, 1, true)]
    [InlineData("blocked", false, 1, true)]
    // A transcript written by the job means it began; a final record means it is over; a job older than KeepEnded is not
    // taken for waiting.
    [InlineData("working", true, 1, false)]
    [InlineData("done", false, 1, false)]
    [InlineData("failed", false, 1, false)]
    [InlineData("working", false, 25, false)]
    public void Waiting_at_start_needs_no_transcript_an_unfinished_job_and_a_recent_start(string state, bool transcript, int hoursAgo, bool waits)
    {
        var job = Maybe.From(new HostedOutcome(state, "stuck on a startup dialog", null));
        var began = T0.AddHours(-hoursAgo);
        // "A transcript" here is one this job wrote: a minute after it began.
        var written = transcript ? Maybe.From(began.AddMinutes(1)) : Maybe<DateTimeOffset>.None;
        Assert.Equal(waits, HostedBook.WaitsAtStart(job, began, written, T0));
    }

    // Deskbar task 64568c3b: a session moved here ("Restart on") has its conversation copied before the resume runs, so it
    // has a transcript while it still waits at a start question. Measured on IT-PC094: copy last written 13:36:16, job
    // began 13:36:42, record "working", detail "stuck on a startup dialog". It waits; once it writes, it has begun.
    [Fact]
    public void A_moved_session_waits_at_its_start_while_its_copied_transcript_is_older_than_the_job()
    {
        var job = Maybe.From(new HostedOutcome("working", "stuck on a startup dialog", null));
        var began = T0.AddMinutes(-2);
        Assert.True(HostedBook.WaitsAtStart(job, began, began.AddSeconds(-26), T0));
        Assert.False(HostedBook.WaitsAtStart(job, began, began.AddSeconds(30), T0));
    }

    [Fact]
    public void Waiting_at_start_needs_a_job_record_and_its_start()
    {
        var job = Maybe.From(new HostedOutcome("working", null, null));
        Assert.False(HostedBook.WaitsAtStart(Maybe<HostedOutcome>.None, T0.AddHours(-1), Maybe<DateTimeOffset>.None, T0));
        Assert.False(HostedBook.WaitsAtStart(job, Maybe<DateTimeOffset>.None, Maybe<DateTimeOffset>.None, T0));
        // Without the job's start there is nothing to compare a copied transcript with: not waiting.
        Assert.False(HostedBook.WaitsAtStart(job, Maybe<DateTimeOffset>.None, T0.AddHours(-1), T0));
    }

    // The ended verdict counts from the last listing, not from the start: a long-running session missed by one poll stays.
    [Fact]
    public void One_missed_poll_does_not_end_a_session()
    {
        var a = Guid.NewGuid();
        var seen = HostedBook.Empty.With(Session(a, HostedState.Running, shortId: "abcd1234"))
            .Seen([new("abcd1234", "abcd1234-full", false, true)], T0.AddHours(3));

        Assert.Equal(HostedState.Running, seen.Seen([], T0.AddHours(3).AddSeconds(15)).Sessions[0].State);
    }

    // A late outcome of an attempt the record has moved on from is not applied (review finding 6).
    [Fact]
    public void Only_the_current_attempt_changes_the_record()
    {
        var a = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Starting, since: T0.AddMinutes(20)));

        Assert.Null(book.Attempt(a, T0, s => s with { ShortId = "late" }).Sessions[0].ShortId);
        Assert.Equal("now", book.Attempt(a, T0.AddMinutes(20), s => s with { ShortId = "now" }).Sessions[0].ShortId);
    }

    [Fact]
    public void A_restart_refuses_the_starts_that_were_in_flight()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var book = HostedBook.Empty.With(Session(a, HostedState.Starting)).With(Session(b, HostedState.Running)).Restarted(T0.AddMinutes(1));

        Assert.Equal(HostedState.Refused, book.Of(a).Value.State);
        Assert.Equal(HostedState.Running, book.Of(b).Value.State);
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
        var book = HostedBook.Empty.With(Session(Guid.NewGuid(), HostedState.Running, "abcd1234", "abcd1234-full") with { Busy = true, LastListed = T0 });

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

    // The client's task was deleted and made anew for the session under another id (Deskbar-reports #181): the record is
    // found by the session's full id. A refused record never is, nor another session's.
    [Fact]
    public void A_record_is_found_by_its_session_when_the_client_names_its_task_by_another_id()
    {
        HostedSession Record(string state) => new(Guid.NewGuid(), state, "abcd1234", "abcd1234-full", @"C:\repos", "Fix", null, DateTimeOffset.UnixEpoch);
        var kept = Record(HostedState.Running);
        var book = HostedBook.Empty.With(Record(HostedState.Refused)).With(kept);

        Assert.Equal(kept, book.Of(kept.TaskId, "abcd1234-full").Value);
        Assert.Equal(kept, book.Of(Guid.NewGuid(), "abcd1234-full").Value);
        Assert.True(book.Of(Guid.NewGuid(), "other").HasNoValue);
    }
}
