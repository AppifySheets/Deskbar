using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// TaskService: the live board, saved on every change and announced through Changed. Design:
// docs/superpowers/specs/2026-11-22-tasks-board-design.md. The clock is a captured field the test moves, so
// nothing here waits.
public sealed class TaskServiceTests
{
    DateTimeOffset clock = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    readonly FakeTaskStore store = new();
    readonly Guid ws = Guid.NewGuid();
    readonly Guid other = Guid.NewGuid();

    TaskService NewService() => new(store, () => clock);

    // A task added to be sorted out is free (no workspace) and flagged in the same save, so nothing sees it unflagged.
    [Fact]
    public void AddSortOut_makes_a_free_task_sorting_out()
    {
        var s = NewService();
        var saves = store.Saves;

        var task = s.AddSortOut("Reply to the landlord", Quadrant.IV, "about the deposit").Value;

        Assert.True(task.SortingOut);
        Assert.True(task.WorkspaceId.HasNoValue);
        Assert.Equal("about the deposit", task.Description);
        Assert.Equal(saves + 1, store.Saves);
        Assert.True(Assert.Single(s.Board.Tasks).SortingOut);
        Assert.True(store.Stored.Tasks.Single().SortingOut);
    }

    // From an add box with pasted pictures: the describe gets the new task's id and its answer is the description, in the
    // same one save as the flag. A failed describe adds nothing at all.
    [Fact]
    public void AddSortOut_with_describe_flags_and_describes_in_one_save_or_adds_nothing()
    {
        var s = NewService();
        var saves = store.Saves;
        var seen = Guid.Empty;

        var task = s.AddSortOut("Picture", Quadrant.IV, id => { seen = id; return Result.Success("the screenshot"); }).Value;

        Assert.Equal(task.Id, seen);
        Assert.True(task.SortingOut);
        Assert.True(task.WorkspaceId.HasNoValue);
        Assert.Equal("the screenshot", task.Description);
        Assert.Equal(saves + 1, store.Saves);

        Assert.True(s.AddSortOut("Another", Quadrant.IV, _ => Result.Failure<string>("disk full")).IsFailure);
        Assert.Single(s.Board.Tasks);
        Assert.Equal(saves + 1, store.Saves);
    }

    static TaskSession Session(string id, DateTimeOffset at) => new(id, @"C:\repos\TaskSpaces", at, Maybe<DateTimeOffset>.None);

    // A session on the paired server keeps the server's id on every entry a handler makes for it (remote sessions step 4,
    // review V1): `task new`, a join of another task, a rejoin. Otherwise the entry looks like this PC's own and the local
    // sweeps end it for not being listed here.
    [Fact]
    public void A_session_said_to_run_on_a_server_gets_its_host_on_every_new_entry()
    {
        var s = NewService();
        var server = Guid.NewGuid();
        Assert.False(s.NewSession("h1", "x").Hosted);

        s.RunsOn("h1", server);

        Assert.Equal(server, s.NewSession("h1", "x").Host.Value);
        Assert.False(s.NewSession("other", "x").Hosted);
    }

    // After a restart the runner's word is gone, but the board still has the hosted entry, which names the server.
    [Fact]
    public void A_hosted_entry_on_the_board_names_its_server()
    {
        var s = NewService();
        var server = Guid.NewGuid();
        s.Create("Remote", ws, Session("h2", clock) with { Host = server });

        Assert.Equal(server, s.HostOf("h2").Value);
        Assert.Equal(server, s.NewSession("h2", "x").Host.Value);
    }

    // Every change the service offers, each run once against a board that has a note and a Claude task, counting a
    // save and a pulse for each.
    [Fact]
    public void Every_change_saves_and_pulses()
    {
        var s = NewService();
        var note = s.AddNote("Dishwasher tablets", ws).Value;
        var claudes = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        var changes = new Func<Result>[]
        {
            () => s.Join(note.Id, Session("s2", clock)),
            () => s.SetStatusLine(claudes.Id, "waiting for CI"),
            () => s.Ask(claudes.Id, "OK to merge?"),
            () => { s.Answered("s1"); return Result.Success(); },
            () => s.MarkDone(claudes.Id),
            () => s.Close(claudes.Id),
            () => s.Reopen(claudes.Id),
            () => s.SetStatus(claudes.Id, TaskStatus.Backlog),
            () => s.Rename(note.Id, "Soap"),
            () => s.MoveTo(note.Id, other),
            () => s.Comment(note.Id, Maybe<string>.None, "Get the big box"),
            () => s.SetFlag(note.Id, TaskFlag.Urgent, true),
            () => s.SetFlag(note.Id, TaskFlag.Important, true),
            () => s.Place(claudes.Id, Quadrant.I, TaskPlace.Before(note.Id)),
            // s2 joined the note above and is still live on it, so this is "Stop Claude and close" (task 37cd7081).
            () => s.Close(note.Id, stoppingClaude: true),
            () => s.UndoClose(note.Id, TaskStatus.Backlog, Maybe<string>.None),
            () => { s.SessionEnded("s2"); return Result.Success(); },
            () => { s.Prune(new HashSet<Guid>()); return Result.Success(); },
            () => s.Delete(note.Id),
        };
        var pulses = 0;
        using var sub = s.Changed.Subscribe(_ => pulses++);

        changes.Select((change, i) => (change, i)).ToList().ForEach(c =>
        {
            var saves = store.Saves;
            var before = pulses;
            Assert.True(c.change().IsSuccess, $"change {c.i}");
            Assert.Equal(saves + 1, store.Saves);
            Assert.Equal(before + 1, pulses);
        });
        Assert.Equal(s.Board, store.Stored);
    }

    // A toggle set to what it already is, or a drop where the task already was, is no change: no save, no pulse,
    // so the bar does not redraw under a click that went nowhere.
    [Fact]
    public void A_flag_or_a_place_that_changes_nothing_saves_nothing()
    {
        var s = NewService();
        var note = s.AddNote("Dishwasher tablets", ws).Value;
        var saves = store.Saves;
        var pulses = 0;
        using var sub = s.Changed.Subscribe(_ => pulses++);

        Assert.True(s.SetFlag(note.Id, TaskFlag.Important, false).IsSuccess);
        Assert.True(s.Place(note.Id, Quadrant.IV, TaskPlace.Top).IsSuccess);

        Assert.Equal(saves, store.Saves);
        Assert.Equal(0, pulses);
    }

    [Fact]
    public void A_refused_change_saves_nothing()
    {
        var s = NewService();
        var note = s.AddNote("Dishwasher tablets", ws).Value;
        var saves = store.Saves;

        Assert.True(s.Reopen(note.Id).IsFailure);
        Assert.True(s.Rename(Guid.NewGuid(), "x").IsFailure);
        Assert.Equal(saves, store.Saves);
    }

    [Fact]
    public void A_failed_save_keeps_the_change_in_memory()
    {
        store.FailSave = true;
        var traced = new List<string>();
        var s = new TaskService(store, () => clock, trace: traced.Add);

        Assert.True(s.AddNote("Dishwasher tablets", ws).IsSuccess);
        Assert.Single(s.Board.Tasks);
        Assert.Contains(traced, line => line.Contains("save failed"));
    }

    [Fact]
    public void A_failed_load_leaves_the_board_empty_and_returns_the_failure()
    {
        store.FailLoad = true;
        var s = NewService();

        Assert.True(s.Load().IsFailure);
        Assert.Empty(s.Board.Tasks);
    }

    // The task UI says when tasks.json could not be read (it starts empty then, and that must not look like
    // "nothing to do"), until Petre dismisses it or a later load works.
    [Fact]
    public void A_failed_load_is_reported_until_dismissed()
    {
        var s = NewService();
        Assert.True(s.LoadProblem.HasNoValue);

        store.FailLoad = true;
        s.Load();
        Assert.Equal("load failed", s.LoadProblem.Value);

        s.DismissLoadProblem();
        Assert.True(s.LoadProblem.HasNoValue);

        s.Load();
        Assert.True(s.LoadProblem.HasValue);
        store.FailLoad = false;
        s.Load();
        Assert.True(s.LoadProblem.HasNoValue);
    }

    // Answered and SessionEnded run on every prompt and every session end, nearly always for a session with no task
    // or nothing to change; those must not write tasks.json or redraw the bar.
    [Fact]
    public void Answering_an_unknown_session_saves_nothing()
    {
        var s = NewService();
        s.Create("Tasks redesign", ws, Session("s1", clock));
        var saves = store.Saves;
        var pulses = 0;
        using var sub = s.Changed.Subscribe(_ => pulses++);

        s.Answered("s9");
        s.Answered("s1");
        s.SessionEnded("s9");

        Assert.Equal(saves, store.Saves);
        Assert.Equal(0, pulses);
    }

    // Review of PR B, M-3: a session may set the same status line again (each prompt's reminder asks it to keep it
    // current); the same text writes nothing and redraws nothing. A closed task still refuses it.
    [Fact]
    public void The_same_status_line_again_saves_and_pulses_nothing()
    {
        var s = NewService();
        var task = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        Assert.True(s.SetStatusLine(task.Id, "waiting for CI").IsSuccess);
        var saves = store.Saves;
        var pulses = 0;
        using var sub = s.Changed.Subscribe(_ => pulses++);

        Assert.True(s.SetStatusLine(task.Id, "  waiting for CI ").IsSuccess);

        Assert.Equal(saves, store.Saves);
        Assert.Equal(0, pulses);
        Assert.True(s.SetStatusLine(task.Id, "merged").IsSuccess);
        Assert.Equal(saves + 1, store.Saves);
        Assert.True(s.Close(task.Id, stoppingClaude: true).IsSuccess);
        Assert.True(s.SetStatusLine(task.Id, "merged").IsFailure);
    }

    [Fact]
    public void Prune_saves_only_when_a_workspace_went()
    {
        var s = NewService();
        s.AddNote("Dishwasher tablets", ws);
        var saves = store.Saves;

        s.Prune(new HashSet<Guid> { ws });
        Assert.Equal(saves, store.Saves);

        s.Prune(new HashSet<Guid> { other });
        Assert.Equal(saves + 1, store.Saves);
        Assert.True(s.Board.Tasks.Single().WorkspaceId.HasNoValue);
    }

    [Fact]
    public void New_ids_come_from_the_given_source()
    {
        var ids = new Queue<Guid>([Guid.Parse("abcd0000-0000-0000-0000-000000000001"), Guid.Parse("abcd0000-0000-0000-0000-000000000002")]);
        var s = new TaskService(store, () => clock, ids.Dequeue);

        var note = s.AddNote("Dishwasher tablets", ws).Value;
        s.Comment(note.Id, Maybe<string>.None, "Big box");

        Assert.Equal(Guid.Parse("abcd0000-0000-0000-0000-000000000001"), note.Id);
        Assert.Equal(Guid.Parse("abcd0000-0000-0000-0000-000000000002"), s.Board.Tasks.Single().Comments.Single().Id);
    }

    // Goals plan, Task 2: the link to a goal is one more change on the task. Setting the goal it already has, or
    // detaching a goal no task names, is no change: no save, no pulse.
    [Fact]
    public void Setting_a_goal_saves_and_pulses_once_and_not_again_for_the_same_goal()
    {
        var s = NewService();
        var note = s.AddNote("Dishwasher tablets", ws).Value;
        var goal = Guid.NewGuid();
        var saves = store.Saves;
        var pulses = 0;
        using var sub = s.Changed.Subscribe(_ => pulses++);

        Assert.True(s.SetGoal(note.Id, goal).IsSuccess);
        Assert.True(s.SetGoal(note.Id, goal).IsSuccess);

        Assert.Equal(saves + 1, store.Saves);
        Assert.Equal(1, pulses);
        Assert.Equal(goal, store.Stored.Tasks.Single().GoalId.Value);

        s.DetachGoal(Guid.NewGuid());
        Assert.Equal(saves + 1, store.Saves);
        s.DetachGoal(goal);
        Assert.Equal(saves + 2, store.Saves);
        Assert.Equal(2, pulses);
        Assert.True(s.Board.Tasks.Single().GoalId.HasNoValue);
        Assert.True(s.SetGoal(Guid.NewGuid(), goal).IsFailure);
        Assert.Equal(saves + 2, store.Saves);
    }

    // The poll runs every few seconds and nearly always finds nothing to change: it must not save or pulse then.
    [Fact]
    public void Reconcile_saves_and_pulses_only_when_a_session_changed()
    {
        var s = NewService();
        s.Create("Tasks redesign", ws, Session("s1", clock));
        var pulses = 0;
        using var _ = s.Changed.Subscribe(_ => pulses++);
        var saves = store.Saves;
        var agent = new ClaudeAgent("s1", Maybe<string>.None, @"C:\repos\TaskSpaces", true, false, "");

        s.Reconcile([agent]);
        Assert.Equal((saves, 0), (store.Saves, pulses));

        s.Reconcile([]);
        Assert.Equal((saves + 1, 1), (store.Saves, pulses));
        Assert.False(s.Board.Tasks.Single().HasLiveSession);
    }

    [Fact]
    public void Adopt_makes_a_task_saves_it_and_refuses_a_session_twice()
    {
        var s = NewService();
        var agent = new ClaudeAgent("s9", Maybe<string>.None, @"C:\repos\TaskSpaces", true, false, "Fix the strip");

        var task = s.Adopt(agent, ws).Value;

        Assert.Equal("Fix the strip", task.Title);
        Assert.Equal(task, store.Stored.Tasks.Single());
        Assert.True(s.Adopt(agent, ws).IsFailure);
        Assert.Single(s.Board.Tasks);
    }

    // Deskbar-reports #181, #183, #184: a task deleted while its session runs comes back as a new task for that session
    // (the keeper adopts it). The old id leads to the new task, which keeps the seal the session was briefed with, through
    // a second delete too.
    [Fact]
    public void A_task_made_for_a_session_whose_task_was_deleted_takes_its_place()
    {
        var s = NewService();
        var agent = new ClaudeAgent("s9", Maybe<string>.None, @"C:\repos\TaskSpaces", true, false, "Fix the strip");
        var first = s.AddNote("code mismatch", ws).Value;
        Assert.True(s.Join(first.Id, s.NewSession("s9", @"C:\repos\TaskSpaces")).IsSuccess);

        Assert.True(s.Delete(first.Id).IsSuccess);
        Assert.True(s.Board.Find(first.Id.ToString()).IsFailure);
        var second = s.Adopt(agent, ws).Value;

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(second.Id, s.Board.Find(first.Id.ToString()).Value.Id);
        Assert.Equal(first.Id, second.SealedAs);
        Assert.Equal(second, store.Stored.Tasks.Single());

        Assert.True(s.Delete(second.Id).IsSuccess);
        var third = s.Create("Code mismatch, again", ws, s.NewSession("s9", @"C:\repos\TaskSpaces")).Value;

        Assert.Equal([second.Id, first.Id], third.FormerIds);
        Assert.Equal(first.Id, s.Board.Tasks.Single().SealedAs);
    }

    // The session went on to another task after the delete, so a task it makes later is not the deleted one's heir; and a
    // session that had already moved off the task before the delete is not remembered at all.
    [Fact]
    public void A_deleted_tasks_place_is_not_taken_by_other_work()
    {
        var s = NewService();
        var gone = s.Create("Deleted", ws, s.NewSession("s9", @"C:\repos\TaskSpaces")).Value;
        var other = s.AddNote("Other work", ws).Value;
        Assert.True(s.Delete(gone.Id).IsSuccess);
        Assert.True(s.Join(other.Id, s.NewSession("s9", @"C:\repos\TaskSpaces")).IsSuccess);

        var made = s.Create("Third thing", ws, s.NewSession("s9", @"C:\repos\TaskSpaces")).Value;

        Assert.Empty(made.FormerIds);
        Assert.True(made.SealId.HasNoValue);

        Assert.True(s.Delete(other.Id).IsSuccess);
        Assert.True(s.Delete(made.Id).IsSuccess);
        Assert.Equal([made.Id], s.Create("Fourth", ws, s.NewSession("s9", @"C:\repos\TaskSpaces")).Value.FormerIds);
    }

    // A session that worked on another task before the deleted one is known to the board all along; its next task is still
    // the deleted one's heir. A paired server's row under the old id is read as the heir's, for that session only.
    [Fact]
    public void An_earlier_task_does_not_keep_the_deleted_ones_place_from_being_taken()
    {
        var s = NewService();
        var session = s.NewSession("s9", @"C:\repos\TaskSpaces");
        var earlier = s.Create("Earlier", ws, session).Value;
        var gone = s.Create("Deleted", ws, session).Value;
        Assert.True(s.Delete(gone.Id).IsSuccess);

        var heir = s.Create("Deleted, again", ws, session).Value;

        Assert.Equal([gone.Id], heir.FormerIds);
        Assert.Equal(heir.Id, s.Board.NowCalled(gone.Id, "s9"));
        Assert.Equal(gone.Id, s.Board.NowCalled(gone.Id, "s1"));
        Assert.Equal(earlier.Id, s.Board.NowCalled(earlier.Id, "s9"));
    }

    // Stalled tasks (spec 2026-11-23-stalled-claude-tasks-design.md): the service keeps the quiet clock between polls,
    // saves only when a task changed hands, and says so in the trace.
    [Fact]
    public void Stalled_keeps_the_clock_saves_on_a_hand_back_and_traces_it()
    {
        var traced = new List<string>();
        var s = new TaskService(store, () => clock, trace: traced.Add);
        var task = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        var busy = new HashSet<string> { "s1" };
        var nobody = new HashSet<string>();

        clock = clock.AddMinutes(60);
        var saves = store.Saves;
        s.Stalled(busy, busy);                // busy an hour after creation: the clock starts now, nothing saved
        Assert.Equal(saves, store.Saves);

        clock = clock.AddMinutes(10);
        s.Stalled(nobody, nobody);              // quiet for 10 minutes since the busy poll: still Claude's
        Assert.Equal(Assignee.Claude, s.Board.Tasks.Single().Assignee);
        Assert.Equal(saves, store.Saves);

        var asked = new List<Guid>();
        using var asks = s.StalledNudges.Subscribe(asked.Add);
        clock = clock.AddMinutes(5);
        s.Stalled(nobody, nobody);              // 15 minutes: the session is asked first (task 8710ac09), nothing saved
        Assert.Equal(Assignee.Claude, s.Board.Tasks.Single().Assignee);
        Assert.Equal([task.Id], asked);
        Assert.Equal(saves, store.Saves);
        Assert.Contains(traced, line => line.Contains("asked the session") && line.Contains(task.Id.ToString()[..8]));

        clock = clock.AddMinutes(5);
        s.Stalled(nobody, nobody);              // no answer in 5 minutes: handed back, saved, traced
        Assert.Equal(Assignee.Me, s.Board.Tasks.Single().Assignee);
        Assert.Equal(saves + 1, store.Saves);
        Assert.Single(asked);
        Assert.Contains(traced, line => line.Contains("handed back") && line.Contains(task.Id.ToString()[..8]));

        s.Stalled(busy, busy);                // the session works again: taken back
        Assert.Equal(Assignee.Claude, s.Board.Tasks.Single().Assignee);
        Assert.Contains(traced, line => line.Contains("taken back"));
    }

    // Deskbar task c8e6967d, spec 2026-11-27-repo-watcher-design.md: the service holds the watch's memory and announces the
    // nudges of each step.
    [Fact]
    public void NudgesFromAStepAreRaised()
    {
        var s = NewService();
        var id = Guid.NewGuid();
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);
        var red = new RedRun(id, "o/r", "Release", "https://x/1", clock);

        s.Watched(new RepoWatchStep(RepoWatchState.Empty, [new WatchNudge(id, "moved")]));
        s.Followed(new FollowStep(RepoWatchState.Empty, [new WatchNudge(id, "failed")], [red]));

        Assert.Equal(["moved", "failed"], heard.Select(n => n.Text));
        Assert.Equal([red], s.RedRuns);
    }

    // Review Focus 2: gh missing or signed out means no poll succeeds, the last success ages and the watch lapses.
    [Fact]
    public void IsWatchedLapsesWhenPollsFail()
    {
        var s = NewService();
        var task = s.Create("Watch", ws, Session("s1", clock)).Value;
        var link = new PullRequestLink("O", "R", 1);
        s.AddPullRequest(task.Id, link);
        var state = RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["o/r"] = clock },
            Seen = new Dictionary<string, PullRequestState> { [link.Key] = PullRequestState.Open },
        };

        s.Watched(new RepoWatchStep(state, []));
        Assert.True(s.IsWatched(s.Board.Tasks.Single()));

        clock = clock.AddMinutes(6);
        Assert.False(s.IsWatched(s.Board.Tasks.Single()));
    }

    [Fact]
    public void Red_runs_older_than_a_day_are_dropped()
    {
        var s = NewService();
        var id = Guid.NewGuid();
        s.Followed(new FollowStep(RepoWatchState.Empty, [], [new RedRun(id, "o/r", "A", "u", clock)]));

        clock = clock.AddDays(2);
        s.Followed(new FollowStep(RepoWatchState.Empty, [], [new RedRun(id, "o/r", "B", "u", clock)]));

        Assert.Equal(["B"], s.RedRuns.Select(r => r.Name));
    }

    // Task 425d78cb: the followed merges outlive a restart. A change to the list is announced (the app saves it), the
    // minute's looks that leave it as it was are not, and a restart takes the saved list back for tasks still on the board.
    [Fact]
    public void Follows_are_announced_on_change_and_restored_after_a_restart()
    {
        var s = NewService();
        var task = s.Create("Release wait", ws, Session("s1", clock)).Value;
        var merge = new FollowedMerge(task.Id, new PullRequestLink("O", "R", 1131), "779e025", clock) { Base = "main" };
        var gone = merge with { TaskId = Guid.NewGuid() };
        var heard = new List<IReadOnlyList<FollowedMerge>>();
        using var _ = s.FollowsChanged.Subscribe(heard.Add);

        var following = RepoWatchState.Empty with { Following = [merge] };
        s.Followed(new FollowStep(following, [], []));
        s.Followed(new FollowStep(following with { LastSuccess = new Dictionary<string, DateTimeOffset> { ["o/r"] = clock } }, [], []));
        Assert.Equal([merge], Assert.Single(heard));

        // The file round trip keeps every field, Base included.
        var saved = FollowsFile.Parse(FollowsFile.Serialize([merge, gone]));
        Assert.Equal([merge, gone], saved);

        var restarted = NewService();
        restarted.Load();
        restarted.RestoreFollows(saved);
        restarted.RestoreFollows(saved);    // twice is once
        Assert.Equal([merge], restarted.Watch.Following);
        Assert.True(restarted.RunWait(task.Id).HasValue);
    }

    [Fact]
    public void A_missing_or_broken_follows_file_restores_nothing()
    {
        var dir = Directory.CreateTempSubdirectory("deskbar-follows-").FullName;
        try
        {
            var path = Path.Combine(dir, FollowsFile.FileName);
            Assert.Empty(FollowsFile.Read(path));
            File.WriteAllText(path, "{ not json");
            Assert.Empty(FollowsFile.Read(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Task 43765c61: a deploy reported reaches the task waiting on the same repository's deploy, with a Deskbar line in
    // its thread, and the reporter itself is not told.
    [Fact]
    public void A_deploy_report_notes_and_announces_the_waiting_task()
    {
        var s = NewService();
        var reporting = s.Create("Activity chips", ws, Session("s1", clock)).Value.Id;
        var waiting = s.Create("Portal accounts", ws, Session("s2", clock)).Value.Id;
        var mine = new PullRequestLink("AppifySheets", "portal", 301);
        var theirs = new PullRequestLink("AppifySheets", "portal", 302);
        s.AddPullRequest(reporting, mine);
        s.AddPullRequest(waiting, theirs);
        s.Arrived(new RunningBuild("AppifySheets", "Deskbar", "2.6.70", "0123456789abcdef0123456789abcdef01234567"),
            new Dictionary<string, PullRequestArrival>
            {
                [mine.Key] = new(PullRequestState.Merged, false),
                [theirs.Key] = new(PullRequestState.Merged, false),
            });
        var noticed = new List<DeployNotice>();
        using var _ = s.DeployNoticed.Subscribe(noticed.Add);

        Assert.True(s.MarkDeployed(reporting, "2026.11.27.23 in the portal log").IsSuccess);

        Assert.Equal(waiting, Assert.Single(noticed).TaskId);
        Assert.Contains("was reported deployed by \"Activity chips\"", s.Board.Tasks.Single(t => t.Id == waiting).Comments.Last().Markdown);
        Assert.Empty(s.Board.Tasks.Single(t => t.Id == reporting).Comments);
        Assert.True(s.StillWaitsOnDeploy(noticed[0]));

        // A third task confirms the same deploy ten minutes later: the waiting task was told within the hour, so it is not
        // told again, and once it reports the deploy itself it no longer waits.
        var confirming = s.Create("Portal search", ws, Session("s3", clock)).Value.Id;
        var third = new PullRequestLink("AppifySheets", "portal", 303);
        s.AddPullRequest(confirming, third);
        s.Arrived(new RunningBuild("AppifySheets", "Deskbar", "2.6.70", "0123456789abcdef0123456789abcdef01234567"),
            new Dictionary<string, PullRequestArrival>
            {
                [mine.Key] = new(PullRequestState.Merged, false),
                [theirs.Key] = new(PullRequestState.Merged, false),
                [third.Key] = new(PullRequestState.Merged, false),
            });
        clock = clock.AddMinutes(10);
        Assert.True(s.MarkDeployed(confirming, "same deploy").IsSuccess);
        Assert.Single(noticed);
        Assert.True(s.MarkDeployed(waiting, "mine runs too").IsSuccess);
        Assert.False(s.StillWaitsOnDeploy(noticed[0]));
    }

    // Deskbar task c5629563, the case it came from: "Advice requests round" merged its pull request, went on building and
    // did not report it, and every later deploy of the repository woke it again. Now the first deploy reported well after
    // the merge is the only one it hears of; the pull request is kept on the task, and a deploy hours later tells nobody.
    [Fact]
    public void A_task_hears_of_one_deploy_per_merged_pull_request()
    {
        var s = NewService();
        var waiting = s.Create("Advice requests round", ws, Session("s2", clock)).Value.Id;
        var theirs = new PullRequestLink("AppifySheets", "portal", 302);
        s.AddPullRequest(waiting, theirs);
        var states = new Dictionary<string, PullRequestArrival>
        {
            [theirs.Key] = new(PullRequestState.Merged, false) { MergedAt = clock.AddHours(-2) },
        };
        var noticed = new List<DeployNotice>();
        using var _ = s.DeployNoticed.Subscribe(noticed.Add);

        // Each report comes from a task of its own with a merged pull request of the same repository.
        void Report(int number, string title)
        {
            var reporting = s.Create(title, ws, Session("r" + number, clock)).Value.Id;
            var link = new PullRequestLink("AppifySheets", "portal", number);
            s.AddPullRequest(reporting, link);
            states[link.Key] = new(PullRequestState.Merged, false) { MergedAt = clock.AddMinutes(-45) };
            s.Arrived(new RunningBuild("AppifySheets", "Deskbar", "2.6.70", "0123456789abcdef0123456789abcdef01234567"), states);
            Assert.True(s.MarkDeployed(reporting, $"{title} runs").IsSuccess);
        }

        Report(401, "Messages page");
        Assert.Equal([theirs.Key], Assert.Single(noticed).Covered);
        Assert.Equal([theirs.Key], s.Board.Tasks.Single(t => t.Id == waiting).DeployNoticed);

        clock = clock.AddHours(3);
        Report(402, "Filter documents by upload date");
        Assert.Single(noticed);
        // A deploy question, had it one, would still be checked on DeployWaits' schedule: the task still waits on the deploy.
        Assert.True(s.StillWaitsOnDeploy(noticed[0]));
    }

    // Task 8710ac09: the session answers the ask with the status line it already had ("still waiting on CI"). The board
    // does not change, but the answer is heard, so the task stays with Claude.
    [Fact]
    public void Stalled_hears_the_same_status_line_set_again_as_an_answer()
    {
        var s = new TaskService(store, () => clock);
        var task = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        s.SetStatusLine(task.Id, "Waiting on CI");
        var nobody = new HashSet<string>();

        clock = clock.AddMinutes(15);
        s.Stalled(nobody, nobody);              // asked
        clock = clock.AddMinutes(1);
        s.SetStatusLine(task.Id, "Waiting on CI");
        clock = clock.AddMinutes(5);
        s.Stalled(nobody, nobody);              // answered: still Claude's

        Assert.Equal(Assignee.Claude, s.Board.Tasks.Single().Assignee);
    }

    // Task 8710ac09: no session could be reached to ask, so nobody can answer, and the task comes to Petre at once.
    [Fact]
    public void A_session_just_handed_a_stop_nudge_counts_as_busy_for_the_grace()
    {
        // Task 8710ac09, review of the branch: a Stop nudge put in the inbox leaves the session idle for a second or two
        // until its waiter wakes it, and a poll in that gap must not read it as a quiet session.
        var s = new TaskService(store, () => clock);
        s.Create("Tasks redesign", ws, Session("s1", clock));
        var asked = new List<Guid>();
        using var asks = s.StalledNudges.Subscribe(asked.Add);
        var nobody = new HashSet<string>();

        clock = clock.AddMinutes(15);
        s.NudgeSent("s1");
        s.Stalled(nobody, nobody);
        Assert.Empty(asked);

        clock = clock.Add(TaskService.NudgeGrace).AddMinutes(15);
        s.Stalled(nobody, nobody);
        Assert.Single(asked);
    }

    // Deskbar task 8d3eeb72: a session on the paired server is never in the busy list, so its hooks say whether it worked. A
    // long turn starts the asks' back-off over; a short one does not.
    [Theory]
    [InlineData(10, 1)]
    [InlineData(9, 2)]
    public void Only_a_long_turn_by_the_hooks_starts_the_asks_over(int turnMinutes, int count)
    {
        var s = new TaskService(store, () => clock);
        var id = s.Create("Tasks redesign", ws, Session("s1", clock)).Value.Id;
        var nobody = new HashSet<string>();
        clock = clock.AddMinutes(15);
        s.Stalled(nobody, nobody);
        clock = clock.AddMinutes(1);
        s.SetStatusLine(id, "waiting on CI");
        s.TurnStarted("s1");
        clock = clock.AddMinutes(turnMinutes);
        s.TurnEnded("s1");

        clock = clock.AddMinutes(30);
        s.Stalled(nobody, nobody);

        Assert.Equal(count, s.StalledAskOf(id)!.Value.Count);
    }

    // Deskbar task 7f745ad8 (report #153): the ask that follows a snooze carries its end, in local time; the next ask, after
    // the session answered with a status line (even the same one again), does not.
    [Fact]
    public void The_ask_after_a_snooze_carries_its_end_until_something_newer_is_heard()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");
        var s = new TaskService(store, () => clock, zone: zone);
        var id = s.Create("Tasks redesign", ws, Session("s1", clock)).Value.Id;
        var nobody = new HashSet<string>();
        s.SetStatusLine(id, "waiting on CI");
        var end = clock.AddHours(2);
        Assert.True(s.Snooze(id, end).IsSuccess);

        clock = end.AddSeconds(20);
        s.WakeDue();
        s.Stalled(nobody, nobody);
        Assert.Null(s.StalledAskOf(id));

        clock = clock.AddMinutes(15);
        s.Stalled(nobody, nobody);
        Assert.Equal(end, s.StalledAskOf(id)!.Value.SnoozeEnded);
        Assert.Equal(TimeSpan.FromHours(4), s.StalledAskOf(id)!.Value.SnoozeEnded!.Value.Offset);

        clock = clock.AddMinutes(1);
        s.SetStatusLine(id, "waiting on CI");
        clock = clock.AddMinutes(30);
        s.Stalled(nobody, nobody);
        Assert.Equal(2, s.StalledAskOf(id)!.Value.Count);
        Assert.Null(s.StalledAskOf(id)!.Value.SnoozeEnded);
    }

    // The PC slept through the snooze's end, and the poll came before the sweep that clears the snooze.
    [Fact]
    public void An_ask_made_before_the_ended_snooze_is_cleared_names_its_end()
    {
        var s = new TaskService(store, () => clock);
        var id = s.Create("Tasks redesign", ws, Session("s1", clock)).Value.Id;
        var nobody = new HashSet<string>();
        var end = clock.AddHours(2);
        Assert.True(s.Snooze(id, end).IsSuccess);

        clock = end.AddHours(1);
        s.Stalled(nobody, nobody);
        Assert.Equal(end, s.StalledAskOf(id)!.Value.SnoozeEnded);
    }

    // A snooze the user ended early did not run out, so the ask says nothing about it.
    [Fact]
    public void A_snooze_ended_early_is_not_named_in_the_ask()
    {
        var s = new TaskService(store, () => clock);
        var id = s.Create("Tasks redesign", ws, Session("s1", clock)).Value.Id;
        var nobody = new HashSet<string>();
        Assert.True(s.Snooze(id, clock.AddHours(2)).IsSuccess);
        clock = clock.AddMinutes(30);
        Assert.True(s.Wake(id).IsSuccess);

        clock = clock.AddMinutes(15);
        s.Stalled(nobody, nobody);
        Assert.Null(s.StalledAskOf(id)!.Value.SnoozeEnded);
    }

    [Fact]
    public void An_undelivered_ask_hands_the_task_back_at_once()
    {
        var s = new TaskService(store, () => clock);
        var task = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        var nobody = new HashSet<string>();

        s.NudgeUndelivered(task.Id);            // never asked: nothing happens
        Assert.Equal(Assignee.Claude, s.Board.Tasks.Single().Assignee);

        clock = clock.AddMinutes(15);
        s.Stalled(nobody, nobody);
        s.NudgeUndelivered(task.Id);

        Assert.Equal(Assignee.Me, s.Board.Tasks.Single().Assignee);
        Assert.True(s.Board.Tasks.Single().HandedBack.HasValue);
    }

    // Deskbar task bb52a87a, the loop guard: a hand-back stored without the asked mark is taken back and asked once; when that
    // ask cannot reach any session, the task comes back marked, and later polls leave it with the user.
    [Fact]
    public void An_unasked_hand_back_whose_ask_cannot_be_delivered_comes_back_once_and_stays()
    {
        var unasked = new TaskBoard([TaskBoard.Empty.Create("Tasks redesign", ws, Session("s1", clock), clock, Guid.NewGuid()).Value.Board.Tasks.Single()
            with { Assignee = Assignee.Me, HandedBack = clock, HandBackAsked = false }]);
        store.Stored = unasked;
        var s = new TaskService(store, () => clock);
        s.Load();
        var asked = new List<Guid>();
        using var asks = s.StalledNudges.Subscribe(asked.Add);
        var nobody = new HashSet<string>();
        var id = s.Board.Tasks.Single().Id;

        clock = clock.AddMinutes(30);
        s.Stalled(nobody, nobody);
        Assert.Equal([id], asked);
        Assert.Equal(Assignee.Claude, s.Board.Tasks.Single().Assignee);

        s.NudgeUndelivered(id);
        Assert.Equal(Assignee.Me, s.Board.Tasks.Single().Assignee);
        Assert.True(s.Board.Tasks.Single().HandBackAsked);

        Enumerable.Range(1, 4).ToList().ForEach(minutes =>
        {
            clock = clock.AddMinutes(15);
            s.Stalled(nobody, nobody);
        });
        Assert.Single(asked);
        Assert.Equal(Assignee.Me, s.Board.Tasks.Single().Assignee);
    }

    // Images in tasks (docs/superpowers/specs/2026-11-24-task-images-design.md): deleting a task deletes its image folder,
    // task-images\<id> under the state folder, so a deleted task leaves no pictures behind. Closing keeps them.
    [Fact]
    public void Delete_removes_the_tasks_image_folder()
    {
        var root = Directory.CreateTempSubdirectory("deskbar-images-").FullName;
        try
        {
            var s = new TaskService(store, () => clock, filesRoot: root);
            var note = s.AddNote("Screenshot", ws).Value;
            var folder = Path.Combine(root, TaskImages.Folder, note.Id.ToString());
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "a.png"), [1, 2, 3]);

            Assert.True(s.Delete(note.Id).IsSuccess);

            Assert.False(Directory.Exists(folder));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Delete_without_an_image_folder_succeeds()
    {
        var root = Directory.CreateTempSubdirectory("deskbar-images-").FullName;
        try
        {
            var s = new TaskService(store, () => clock, filesRoot: root);
            var note = s.AddNote("No pictures", ws).Value;

            Assert.True(s.Delete(note.Id).IsSuccess);
        }
        finally { Directory.Delete(root, true); }
    }

    [WindowsFact]
    public void ExpandImages_makes_image_paths_absolute_under_the_files_root()
    {
        var s = new TaskService(store, () => clock, filesRoot: @"C:\S");

        Assert.Equal(@"![image](<C:\S\task-images\t\1.png>)", s.ExpandImages("![image](task-images/t/1.png)"));
        // With no files root (a test, or a service built before the state folder is known) the markdown is as stored.
        Assert.Equal("![image](task-images/t/1.png)", NewService().ExpandImages("![image](task-images/t/1.png)"));
    }

    // `task brief` (spec docs/superpowers/specs/2026-12-10-task-issue-design.md): each brief replaces the last, an empty or
    // over-long one is refused and changes nothing.
    [Fact]
    public void A_brief_replaces_the_last_one()
    {
        var s = NewService();
        var note = s.AddNote("Brief me", ws).Value;

        Assert.True(s.SetBrief(note.Id, "a").IsSuccess);
        clock = clock.AddMinutes(5);
        Assert.True(s.SetBrief(note.Id, " b ").IsSuccess);

        var brief = s.Board.Tasks.Single(t => t.Id == note.Id).Brief.Value;
        Assert.Equal("b", brief.Text);
        Assert.Equal(clock, brief.At);
    }

    [Fact]
    public void A_brief_over_4000_characters_is_refused()
    {
        var s = NewService();
        var note = s.AddNote("Brief me", ws).Value;
        Assert.True(s.SetBrief(note.Id, "kept").IsSuccess);

        var refused = s.SetBrief(note.Id, new string('x', 4001));

        Assert.True(refused.IsFailure);
        Assert.Contains("4,000", refused.Error);
        Assert.Contains("4,001", refused.Error);
        // The refusal changed nothing; exactly 4,000 is the limit and is accepted.
        Assert.Equal("kept", s.Board.Tasks.Single(t => t.Id == note.Id).Brief.Value.Text);
        Assert.True(s.SetBrief(note.Id, new string('x', 4000)).IsSuccess);
    }

    [Fact]
    public void An_empty_brief_is_refused()
    {
        var s = NewService();
        var note = s.AddNote("Brief me", ws).Value;

        Assert.True(s.SetBrief(note.Id, "  \n ").IsFailure);
        Assert.False(s.Board.Tasks.Single(t => t.Id == note.Id).Brief.HasValue);
    }

    // Task 98f5441f: a description, comment, comment edit or question written with the absolute picture path a session
    // was handed is stored relative, so the panel shows it as a thumbnail (TaskService.CompactImages).
    [WindowsFact]
    public void Text_coming_in_stores_absolute_picture_paths_relative()
    {
        var s = new TaskService(store, () => clock, filesRoot: @"C:\S");
        var note = s.AddNote("Look", ws).Value;
        const string written = "See this\n\n" + @"![image](<C:\S\task-images\t\1.png>)";
        const string stored = "See this\n\n![image](task-images/t/1.png)";

        Assert.True(s.Describe(note.Id, written).IsSuccess);
        Assert.True(s.Comment(note.Id, TaskComment.ManagerAuthor, written).IsSuccess);
        // Only the user's own comments can be edited, so the edit goes on one of theirs.
        Assert.True(s.Comment(note.Id, Maybe<string>.None, "first").IsSuccess);
        var comment = s.Board.Tasks.Single(t => t.Id == note.Id).Comments.Last();
        Assert.True(s.EditComment(comment.Id, written + " ").IsSuccess);
        Assert.True(s.Ask(note.Id, written).IsSuccess);

        var task = s.Board.Tasks.Single(t => t.Id == note.Id);
        Assert.Equal(stored, task.Description);
        Assert.Equal(stored, task.Question.Value);
        Assert.All(task.Comments.Where(c => c.Markdown.Contains("![image]")), c => Assert.Equal(stored, c.Markdown.TrimEnd()));
        // With no files root the text is stored as written.
        Assert.Equal(written, NewService().CompactImages(written));
    }

    // STOP AND SEND ON WAITING COMMENTS (Deskbar task 7db38826): asked for only while one of his comments is marked "sent,
    // not read yet", by the comment or by the task, and announced by the task's id. Nothing waits once it is read, and a
    // session's comment never counts as his.
    [Fact]
    public void Stop_and_send_goes_only_while_one_of_his_comments_waits()
    {
        var s = NewService();
        var note = s.AddNote("Long turn", ws).Value;
        var heard = new List<Guid>();
        using var _ = s.StopsAndSends.Subscribe(heard.Add);
        s.Comment(note.Id, Maybe<string>.None, "what are you doing?");
        s.Comment(note.Id, "s1", "a session's");
        var (his, sessions) = (s.Board.Tasks.Single().Comments[0], s.Board.Tasks.Single().Comments[1]);

        Assert.True(s.StopAndSendWaiting(note.Id).IsFailure);
        s.MarkComments([his.Id, sessions.Id], CommentMark.Sent);
        Assert.True(s.StopAndSend(sessions.Id).IsFailure);
        Assert.True(s.StopAndSend(his.Id).IsSuccess);
        Assert.True(s.StopAndSendWaiting(note.Id).IsSuccess);
        s.MarkComments([his.Id], CommentMark.Read);
        Assert.True(s.StopAndSend(his.Id).IsFailure);

        Assert.Equal([note.Id, note.Id], heard);
    }

    // A comment wakes its session (plan 2026-11-24-comment-wakes-session, Task 2): only Petre's own new comments are
    // announced. A session's comment, Deskbar's own line, an edit and a comment marked not to wake are not.
    [Fact]
    public void Only_his_own_new_comments_are_announced()
    {
        var s = NewService();
        var note = s.AddNote("Paste images", ws).Value;
        var heard = new List<(Guid Task, string Markdown)>();
        using var _ = s.Commented.Subscribe(c => heard.Add((c.TaskId, c.Comment.Markdown)));

        s.Comment(note.Id, Maybe<string>.None, "his");
        s.Comment(note.Id, "s1", "a session's");
        s.Note(note.Id, "Deskbar's line");
        s.Comment(note.Id, Maybe<string>.None, "his, by a session", wakes: false);
        s.EditComment(s.Board.Tasks.Single().Comments[0].Id, "his, edited");

        Assert.Equal([(note.Id, "his")], heard);
    }

    [Fact]
    public void A_refused_comment_is_not_announced()
    {
        var s = NewService();
        var heard = 0;
        using var _ = s.Commented.Subscribe(_ => heard++);

        Assert.True(s.Comment(Guid.NewGuid(), Maybe<string>.None, "to no task").IsFailure);

        Assert.Equal(0, heard);
    }

    // A note added with its description (the tasks panel's add box with pictures pasted into it): the description is
    // made from the new task's own id, because the pictures are filed under it, and the note and its description are one
    // save and one pulse, so nothing ever sees the task without them.
    [Fact]
    public void A_note_with_a_description_is_one_save()
    {
        var s = NewService();
        var pulses = 0;
        using var sub = s.Changed.Subscribe(_ => pulses++);
        var describedFor = Guid.Empty;

        var note = s.AddNote("Picture", ws, Quadrant.IV, Maybe<Guid>.None, id =>
        {
            describedFor = id;
            return Result.Success($"![image](task-images/{id}/1.png)");
        }).Value;

        Assert.Equal(note.Id, describedFor);
        Assert.Equal($"![image](task-images/{note.Id}/1.png)", note.Description);
        Assert.Equal(note.Description, s.Board.Tasks.Single().Description);
        Assert.Equal(1, store.Saves);
        Assert.Equal(1, pulses);
    }

    // The pictures could not be written: no task, no save, and the reason comes back for the problem line.
    [Fact]
    public void A_description_that_fails_adds_nothing()
    {
        var s = NewService();

        var added = s.AddNote("Picture", ws, Quadrant.IV, Maybe<Guid>.None, _ => Result.Failure<string>("disk full"));

        Assert.Equal("disk full", added.Error);
        Assert.Empty(s.Board.Tasks);
        Assert.Equal(0, store.Saves);
    }

    // A session's answer in its reply is stored on the task it answers (TaskItem.AnsweredInReply, read by
    // RepliedTasks.LastWordIsYours), so a Deskbar restart does not forget it. Only a turn that began after the ask counts.
    [Fact]
    public void A_turn_that_began_after_the_ask_stores_its_end_on_the_waiting_task()
    {
        var s = NewService();
        var task = s.Create("Pick a colour", ws, Session("s1", clock)).Value;
        s.TurnStarted("s1");
        clock = clock.AddSeconds(30);
        s.Ask(task.Id, "Blue or green?");
        clock = clock.AddSeconds(5);
        // The turn that asked ends: it began before the ask, so it answers nothing.
        var saves = store.Saves;
        s.TurnEnded("s1");
        Assert.True(s.Board.Tasks.Single().AnsweredInReply.HasNoValue);
        Assert.Equal(saves, store.Saves);

        // His reply starts a turn and the session answers in its reply: the end of that turn is stored and saved.
        clock = clock.AddSeconds(20);
        s.TurnStarted("s1");
        clock = clock.AddSeconds(7);
        s.TurnEnded("s1");

        Assert.Equal(clock, s.Board.Tasks.Single().AnsweredInReply.GetValueOrDefault());
        Assert.Equal(TaskStatus.WaitingOnYou, s.Board.Tasks.Single().Status);
        Assert.Equal(saves + 1, store.Saves);
        Assert.Equal(clock, store.Stored.Tasks.Single().AnsweredInReply.GetValueOrDefault());
    }

    // Deskbar task d9e8af73: the transcript's word on a turn's end (ClaudeSessions.TurnSeed) seeds the cap's mark only for a
    // session no hook has spoken for since the start, and does none of TurnEnded's other work.
    [Fact]
    public void A_turn_end_read_from_the_transcript_marks_only_a_session_no_hook_spoke_for()
    {
        var s = NewService();
        _ = s.Create("Watch the redeploy", ws, Session("s1", clock)).Value;
        var saves = store.Saves;
        var before = clock.AddMinutes(-12);

        Assert.True(s.TurnEndedBeforeStart("s1", before));
        Assert.Equal(before, s.TurnsEnded["s1"]);
        Assert.True(ClaudeRunning.TurnEndedByHook("s1", s.TurnsStarted, s.TurnsEnded));
        Assert.Equal(saves, store.Saves);

        // A prompt heard afterwards starts a turn as usual: the session runs again.
        s.TurnStarted("s1");
        Assert.False(ClaudeRunning.TurnEndedByHook("s1", s.TurnsStarted, s.TurnsEnded));

        // A session a hook has spoken for is left alone, whichever hook it was.
        s.TurnStarted("s2");
        Assert.False(s.TurnEndedBeforeStart("s2", before));
        Assert.False(s.TurnsEnded.ContainsKey("s2"));
        s.TurnEnded("s3");
        var heard = s.TurnsEnded["s3"];
        Assert.False(s.TurnEndedBeforeStart("s3", before));
        Assert.Equal(heard, s.TurnsEnded["s3"]);
    }

    [Fact]
    public void A_turn_in_a_task_that_does_not_wait_stores_nothing()
    {
        var s = NewService();
        var working = s.Create("Pick a colour", ws, Session("s1", clock)).Value;
        var saves = store.Saves;
        clock = clock.AddSeconds(5);
        s.TurnStarted("s1");
        clock = clock.AddSeconds(7);
        s.TurnEnded("s1");
        // A session that is on no task either.
        s.TurnStarted("nobody");
        s.TurnEnded("nobody");

        Assert.Equal(TaskStatus.InProgress, s.Board.Tasks.Single(t => t.Id == working.Id).Status);
        Assert.True(s.Board.Tasks.Single().AnsweredInReply.HasNoValue);
        Assert.Equal(saves, store.Saves);
    }

    sealed class FakeTaskStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;
        public int Saves { get; private set; }
        public bool FailSave { get; set; }
        public bool FailLoad { get; set; }

        public Result<TaskBoard> Load() => FailLoad ? Result.Failure<TaskBoard>("load failed") : Stored;

        public Result Save(TaskBoard board)
        {
            Saves++;
            if (FailSave) return Result.Failure("save failed");
            Stored = board;
            return Result.Success();
        }
    }
}
