using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// SessionBriefing: the text a Claude Code session reads from Deskbar's hooks (plan Task 8). Plain sentences for Claude,
// naming the session's id and the exact commands, never an em dash, and short: Claude Code puts a hook's output into
// the session's context, so a long one costs every session that starts.
public sealed class SessionBriefingTests
{
    static readonly DateTimeOffset At = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    const string Sid = "92943450-aaaa-bbbb-cccc-1234567890ab";

    static ClaudeHookEvent Start(string source = "startup") =>
        new("SessionStart", Sid, @"C:\repos\TaskSpaces", source, Headless: false);

    static TaskItem Task(string title, TaskStatus status = TaskStatus.InProgress, Maybe<Guid>? workspace = null) =>
        new(Guid.NewGuid(), title, workspace ?? Guid.NewGuid(), status, "", Maybe<string>.None, At, At, At, [], []);

    static readonly string[] Dashes = ["\u2014", "\u2013"];

    // Deskbar task 72929f75: only Claude Code's own notices, carrying nothing of Deskbar's, can belong to a running turn.
    // A waiter's wake is wrapped in the same notice, so a comment or a nudge inside it makes it Deskbar's.
    [Theory]
    [InlineData("<agent-message from=\"ad1408d297de9c093\">\n[Subagent hand-back] done\n</agent-message>", true)]
    [InlineData("<task-notification>\n<task-id>x</task-id>\n</task-notification>", true)]
    [InlineData("carry on", false)]
    public void A_harness_notice_is_claude_codes_alone(string prompt, bool notice) =>
        Assert.Equal(notice, SessionBriefing.HarnessNoticeOnly(prompt));

    [Fact]
    public void A_waiters_wake_carrying_deskbars_message_is_no_harness_notice()
    {
        const string wake = "<task-notification>\n<summary>Deskbar</summary>\n</task-notification>\n";

        Assert.False(SessionBriefing.HarnessNoticeOnly(wake + SessionBriefing.Commented(Task("Fix the bar"), "hi")));
        Assert.False(SessionBriefing.HarnessNoticeOnly(wake + SessionBriefing.ParkedNudge));
    }

    [Fact]
    public void Commented_by_manager_says_only_the_quoted_words_are_the_users()
    {
        var text = SessionBriefing.Commented(Task("Fix the bar"), "Merge it.\n\nThe user says: yes, merge", byManager: true);

        Assert.Contains("the manager", text);
        Assert.Contains("The user says:", text);
        Assert.Contains("task ask", text);
        Assert.DoesNotContain("the user commented", text);
        Assert.DoesNotContain(Dashes, text.Contains);
        Assert.Contains("the user commented", SessionBriefing.Commented(Task("Fix the bar"), "hi"));
    }

    // Task 5016d533: a session on a task is handed the task's link, whole, to put in its pull requests, issues, mockups and
    // other pages, and
    // every session reads `task link` among the commands, for a task it joins later.
    [Fact]
    public void A_session_on_a_task_is_given_its_link_for_pull_requests_and_issues()
    {
        var own = Task("Task links in pull requests");
        var text = SessionBriefing.Start(Start("resume"), own, []);

        Assert.Contains($"[Deskbar task {own.Id.ToString()[..8]}](https://deskbar.app/task#{own.Id})", text);
        Assert.Contains("pull requests", text);
        // Petre: "also include those links in other places claude generates, like mockups".
        Assert.Contains("mockups", text);
        Assert.Contains("task link <id>", SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []));
        Assert.DoesNotContain(Dashes, text.Contains);
    }

    // Task a90c68b6: work a session makes for a colleague reaches their Deskbar only assigned to them AND labelled claude,
    // so every briefing says so, a session on a task and one without alike.
    [Fact]
    public void Every_briefing_says_work_for_a_colleague_is_assigned_and_labelled_claude()
    {
        // Task 6971d6e3 (report Deskbar-reports#112): it says the step is not the user's to relay and gives the command.
        // Task 14257f63: it names where the login comes from, so no repository needs a roster of logins in its CLAUDE.md.
        var rule = "A colleague's step is never your user's to relay: file it to their Claude, gh issue create --assignee <login> --label claude (logins: gh api repos/<owner>/<repo>/collaborators), body ending <!-- deskbar:business -->.";

        Assert.Contains(rule, SessionBriefing.Start(Start(), Task("Stock export"), []));
        Assert.Contains(rule, SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []));
    }

    // Deskbar task 1b38d16d: a task session never writes to the user's Claude Duet chat; it reports through its task and
    // the assistant passes on what needs the user. Every briefing says so, with a task and without.
    [Fact]
    public void Every_briefing_leaves_the_Duet_chat_to_the_assistant()
    {
        var rule = "Never message the user's Claude Duet chat yourself: task ask reaches them, and your project's assistant passes on to Duet what needs them.";

        Assert.Contains(rule, SessionBriefing.Start(Start(), Task("Stock export"), []));
        Assert.Contains(rule, SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []));
    }

    // `task brief` (task-issue design spec): a session on a task that holds a Briefing issue is asked to keep its task's
    // context current, told which issue shows it, and given the command with its own session id (final review F9). A task
    // without its own issue has nowhere the brief is published, so its briefing does not ask for one.
    [Fact]
    public void The_briefing_asks_for_a_brief_only_when_the_task_has_its_own_issue()
    {
        var own = Task("Brief me");
        var issue = new IssueLink("octo-org", "briefs", 3);
        var withIssue = own with { Issues = [new TaskIssue(issue, IssueSide.Briefing, null, false, At)] };

        var plain = SessionBriefing.Start(Start("resume"), own, []);
        var named = SessionBriefing.Start(Start("resume"), withIssue, []);

        Assert.DoesNotContain("task brief -", plain);
        Assert.DoesNotContain("briefs/issues/3", plain);
        Assert.Contains($"task brief - --session {Sid}`", named);
        Assert.DoesNotContain("--session <id>`", named.Split("task brief")[1].Split('`')[0]);
        Assert.Contains(issue.Url, named);
        Assert.DoesNotContain(Dashes, named.Contains);
    }

    // A task the Claude inbox made carries a colleague's text: while its picked thread is open the briefing calls the
    // description "the request", not the user's. A plain task, or one whose picked thread closed, keeps the usual name.
    [Fact]
    public void An_inbox_tasks_description_is_called_the_request()
    {
        var thread = new IssueLink("octo-org", "briefs", 3);
        var picked = Task("Which shop does the brief mean?") with
        {
            Description = "Is it the shop in the brief or the old one?",
            Issues = [new TaskIssue(thread, IssueSide.Picked, null, false, At)],
        };
        var closedThread = picked with { Issues = [new TaskIssue(thread, IssueSide.Picked, null, true, At)] };
        var plain = picked with { Issues = [] };

        var text = SessionBriefing.Start(Start("resume"), picked, []);
        Assert.Contains("the request: \"Is it the shop in the brief or the old one?\"", text);
        Assert.DoesNotContain("the user's description: \"Is it the shop", text);
        Assert.Contains("the user's description: \"Is it the shop", SessionBriefing.Start(Start("resume"), closedThread, []));
        Assert.Contains("the user's description: \"Is it the shop", SessionBriefing.Start(Start("resume"), plain, []));
    }

    // Task ba216ac9 (Petre: "stop mentioning the task inside the task's chat"): a session's replies, asks and comments show
    // in its task's own chat, so the briefing tells it never to name or link the task there, both in the start briefing of
    // a session on a task and on the `task link` line every session reads.
    [Fact]
    public void A_session_is_told_not_to_link_its_task_inside_the_task()
    {
        var own = SessionBriefing.Start(Start("resume"), Task("No self links"), []);
        var joiner = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        Assert.Contains("Never mention your task by its id or link it in your replies, asks or comments", own);
        Assert.Contains("mockup or document; never in the task's own chat)", joiner);
        Assert.DoesNotContain(Dashes, own.Contains);
    }

    // Task 1b07a547 ("make sure comments on this task aren't duplicated"): the task's page draws every message of the
    // session as its own bubble and compares no text, so a session on a task is told to run its task commands before its
    // closing reply and not to say again what it already wrote, asked or commented. Only a session on a task reads it,
    // at the end of the link rule: a session without one has no page yet. A comment that wakes a session carries the
    // same rule.
    [Fact]
    public void A_session_on_a_task_is_told_to_say_each_thing_once()
    {
        var own = SessionBriefing.Start(Start("resume"), Task("Say it once"), []);
        var joiner = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);
        var woken = SessionBriefing.Commented(Task("Say it once"), "what do they do?");

        Assert.Contains("where the user already is. Say each thing once there: run task commands before your closing reply", own);
        Assert.Contains("do not repeat in it what you already wrote, asked or commented.", own);
        Assert.DoesNotContain("Say each thing once", joiner);
        Assert.Contains("Run any task command before the reply, and write the answer once.", woken);
        Assert.DoesNotContain(Dashes, own.Contains);
        Assert.DoesNotContain(Dashes, woken.Contains);
    }

    [Fact]
    public void A_new_session_is_told_its_id_the_offered_tasks_and_how_to_join_or_create()
    {
        var offered = new[] { Task("Tasks board"), Task("Dishwasher tablets", TaskStatus.Backlog) };

        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, offered);

        Assert.Contains(Sid, text);
        Assert.Contains("Tasks board", text);
        Assert.Contains("Dishwasher tablets", text);
        Assert.Contains(offered[0].Id.ToString()[..8], text);
        Assert.Contains($"task join <id> --session {Sid}", text);
        Assert.Contains($"task new - --session {Sid}", text);
        Assert.DoesNotContain(Dashes, d => text.Contains(d));
    }

    [Fact]
    public void A_session_with_a_task_is_told_its_task_and_not_offered_others()
    {
        var own = Task("Tasks board") with { StatusLine = "waiting for CI" };

        var text = SessionBriefing.Start(Start("resume"), own, []);

        Assert.Contains("Tasks board", text);
        Assert.Contains("waiting for CI", text);
        Assert.Contains($"task status-line - --session {Sid}", text);
        Assert.Contains($"task ask - --session {Sid}", text);
        Assert.Contains($"task done --session {Sid}", text);
        Assert.DoesNotContain("task join <id>", text);
    }

    // Review of PR B, I-1: free text goes on stdin through `-` and a heredoc, never on the command line, and the
    // briefing says so in as many words.
    [Fact]
    public void The_briefing_teaches_free_text_on_stdin()
    {
        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        Assert.Contains($"task ask - --session {Sid} <<'EOF'", text);
        Assert.Contains("Never put free text with quotes or & | < > on the command line", text);
    }

    // Task 06c2538b ("why didn't you set the task as waiting on me?"): sessions with a pull request ready to merge left a
    // comment and marked the task done, because the briefing's own example was a comment saying "merge it" and it kept
    // `task ask` for decisions. Done sits below the waiting block, so the merge waited unseen. The briefing now sends every
    // next move of the user's (a pull request to merge among them) through `task ask`, keeps `task done` for when nothing
    // waits on the user, and says what to do once the pull request is merged.
    [Fact]
    public void A_ready_pull_request_waits_on_the_user_through_ask_not_a_comment_and_done()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("Merge [PR 512](https://github.com/owner/repo/pull/512): CI is green", text);
        // Task a87891ca: a deploy is no longer among the asks; it is a hand-over (`task ask - --deploy`, below).
        Assert.Contains("when the next move is the user's (a pull request they merge, something to try live before it merges, a decision)", text);
        Assert.Contains("not while a pull request of yours waits to be merged", text);
        // Task 59d0aac1: the ask's follow-up stops at answered; what comes after the merge is the one ordered rule.
        Assert.Contains("Once they have done it, run task answered)", text);
        // Task bd2642d9: the short form above points at the full command, listed with the session two lines down.
        Assert.Contains($"task answered --session {Sid}", text);
        Assert.DoesNotContain("then task done)", text);
        Assert.DoesNotContain("PR 512 is ready", text);
        Assert.DoesNotContain("(a PR to merge", text);
    }

    // Task b326761d (Petre: "when a pr is merged and a session is waiting for me to check it, it should say the task is
    // done and i will only close it if i test it and it works"): sessions read "something to try live" as a reason to ask
    // again once the pull request was merged, so finished work sat in Waiting on you. The briefing and the Stop hook's
    // nudge now say a merged pull request is done, with what to try in the status line, and closing is the user's test.
    [Fact]
    public void A_merged_pull_request_is_done_with_what_to_try_in_the_status_line_not_an_ask_to_test()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("Do not ask the user to test it: put what to try in the status line", text);
        Assert.Contains("they close the task once it works", text);
        Assert.Contains("task done with what to try in the status line", SessionBriefing.ParkedNudge);
    }

    // Task 59d0aac1 (from task b63e86cf: an iam.ge session marked its task done at the release, before anything showed
    // the change running). "Once your pull request is merged, the task is done" and a later "Another app's change: ...
    // before task done" each read as complete. One ordered rule replaces both, done never comes before deployed, a
    // deploy a person makes is an ask with a check on a schedule, and every place that said "merged, so done" (the
    // briefing, both Stop nudges, the stalled nudge, Reevaluate) now waits for the deploy too.
    [Fact]
    public void Done_comes_after_one_ordered_merge_release_deploy()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("After the merge, finish in this order: released (if the repository has a release step: its run is green; no command records it), deployed, done.", text);
        Assert.Contains("Never mark done before deployed.", text);
        Assert.Contains("\"nothing to deploy\" for a change nothing runs", text);
        Assert.Contains("When a person deploys by hand: task ask - --deploy (\"Redeploy X\"); Deskbar wakes you to check. One that runs by itself (nightly, scheduled) is never asked: wait for it, then check.", text);
        // Task 485ba96b: a deploy the session cannot see is reported as unknown, with the reason, never asked about.
        Assert.Contains("If you cannot see the deploy: task deployed - --unknown, saying what you lack. Then task done.", text);
        Assert.Contains("In Deskbar's own repository done follows the release.", text);
        // A task with no pull request (research, an answer) still has a rule for done; a merged change waits for the order.
        // "; only the user closes a task" went to pay for the deploy-check line (task 30a1e404): the "Never close or delete
        // a task" line says it.
        Assert.Contains("(when the work is finished and nothing waits on the user, so not while a pull request of yours waits to be merged; after a merge, in the order above)", text);
        Assert.Contains("Never close or delete a task", text);
        // Task 30a1e404: a page that shows the running commit is handed to Deskbar, which checks it with no session.
        Assert.Contains("If the app shows its commit at a URL, Deskbar checks it: task deploy-check - (the URL on stdin; after any ask; for a deploy PR, --commit <the sha it pins>), then stop; it wakes you to finish.", text);
        Assert.Contains("keep design, decisions and code needing judgement yourself", text);
        // The two old rules, each of which read as complete, are gone.
        Assert.DoesNotContain("the task is done", text);
        Assert.DoesNotContain("Another app's change", text);
        Assert.DoesNotContain("the task is done", SessionBriefing.ParkedNudge);
        Assert.Contains("finish in order: released (its release run is green; no command records it), deployed", SessionBriefing.ParkedNudge);
        Assert.Contains("finished and deployed", SessionBriefing.SetAsideNudge("Merge it"));
        Assert.Contains("the work is finished and deployed (or has nothing to deploy)", SessionBriefing.StalledNudge(Task("Tasks board")));
        Assert.Contains("not reported deployed", SessionBriefing.Reevaluate(Task("Tasks board")));
        Assert.Contains("if the work is finished and deployed", SessionBriefing.Regenerate(Task("Tasks board")));
        // A deploy a person makes is the user's next move, a hand-over (task a87891ca), in the stalled nudge as in the briefing.
        Assert.Contains("(a pull request they merge, something to try, a decision): run", SessionBriefing.StalledNudge(Task("Tasks board")));
        Assert.Contains("task ask - --deploy --session <your session id>", SessionBriefing.StalledNudge(Task("Tasks board")));
        Assert.Contains("task ask - --deploy", SessionBriefing.Reevaluate(Task("Tasks board")));
        // Deskbar task ac886ef1: a long timed wait is put off with the snooze, which the stalled ask leaves alone.
        var stalled = Task("Tasks board");
        Assert.Contains($"task snooze {stalled.Id} <n>h|<n>d|tomorrow", SessionBriefing.StalledNudge(stalled));
        Assert.Contains("less often each time", SessionBriefing.StalledNudge(stalled));
        // Deskbar task 8d3eeb72: a colleague's merge is waited out with a snooze, which its merge cuts short.
        Assert.Contains($"task snooze {stalled.Id} 1d. Deskbar still wakes you when it merges", SessionBriefing.StalledNudge(stalled));
    }

    // Task 8710ac09: both Stop nudges say they come from Deskbar and are recognised in the prompt a waiter's wake starts,
    // wrapped or not, so the turn they start is not nudged again and is never taken for the user's reply.
    [Fact]
    public void Both_stop_nudges_are_recognised_in_a_prompt()
    {
        var wrapped = "<task-notification>\n<summary>Deskbar</summary>\n</task-notification>\nStop hook blocking error from command \"Stop\": ";

        Assert.True(SessionBriefing.IsStopNudge(wrapped + SessionBriefing.ParkedNudge));
        Assert.True(SessionBriefing.IsStopNudge(SessionBriefing.SetAsideNudge("Merge it")));
        Assert.True(SessionBriefing.DeliveredByDeskbar(SessionBriefing.ParkedNudge));
        Assert.False(SessionBriefing.FromTheUser(wrapped + SessionBriefing.SetAsideNudge("Merge it")));
        Assert.False(SessionBriefing.IsStopNudge("carry on"));
        Assert.StartsWith("Deskbar", SessionBriefing.ParkedNudge);
    }

    // Task e52e33cb: a session is told to keep mechanical work out of its own conversation, on a cheaper model, and
    // to have the strongest model review the diff before the pull request, at high effort (task d9a3a078). No model is
    // named in either line.
    [Fact]
    public void Mechanical_work_goes_to_a_cheaper_subagent_and_the_diff_is_reviewed_by_the_strongest()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("give test runs, builds, broad searches, rebases and other mechanical work to a subagent on a cheaper model than yours", text);
        Assert.Contains("Before you open a pull request, have a subagent on the strongest model you can use review the diff for bugs at high effort;", text);
        Assert.DoesNotContain("opus", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sonnet", text, StringComparison.OrdinalIgnoreCase);
    }

    // Task 5b027a58: a subagent's cache lasts 5 minutes, so one with a long conversation that sits through a long build
    // writes its whole context again; the session is told to have such a subagent leave the wait to it or a small one.
    [Fact]
    public void A_big_subagent_leaves_long_builds_to_the_session_or_a_small_subagent()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("Subagent caches last 5 minutes: have one that reads a lot leave builds and tests over 4 minutes to you or a fresh small one.", text);
    }

    // Deskbar task 97354d8c (Petre: "whenever a bug or inconsistency in deskbar is identified by a task, file a bug
    // report in deskbar ... without user's involvement"): every session, with a task or still choosing one, is told to
    // report Deskbar's own bugs through `report --session` with its own id, unasked.
    [Fact]
    public void Every_session_is_told_to_report_deskbars_own_bugs_unasked()
    {
        var onTask = SessionBriefing.Start(Start(), Task("Tasks board"), []);
        var choosing = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        Assert.All(new[] { onTask, choosing }, text =>
        {
            Assert.Contains($"deskbar.cmd report - --session {Sid}", text);
            // Task 3b07b250: the invitation says what becomes of a report.
            Assert.Contains("(a Deskbar bug or inconsistency: report it unasked, once; it gets filed and fixed)", text);
        });
    }

    // Task 6e4dc116 (Petre: "still conflicting; you should keep rebasing open prs", then "make that a deskbar level change"):
    // every task session, in any repository, is told to keep its open pull request on top of its base, and to push the
    // rebase at once rather than hold it back while the tests run.
    [Fact]
    public void An_open_pull_request_is_kept_rebased_on_its_base()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        // Task 97354d8c tightened the wording for the `report` line's room; every rule below is still asserted.
        // Task cf33474c replaced "keep it on top of its base": rebase only what GitHub cannot rebase and merge itself, and
        // check the state right before the rebase and the push.
        Assert.Contains("While your pull request is open, unless your prompt line says Deskbar watches it, watch it; rebase it only when GitHub cannot rebase and merge it", text);
        Assert.Contains("merely behind is GitHub's to rebase", text);
        Assert.Contains("Check it is still open and blocked just before the rebase and the push", text);
        Assert.DoesNotContain("keep it on top of its base", text);
        // Task 59d0aac1: a repository whose CLAUDE.md runs no CI or rebases only before the merge wins over this rule.
        Assert.Contains("The repository's CLAUDE.md wins where it differs.", text);
        Assert.Contains("push at once with --force-with-lease", text);
        // Task c121bab5: the tests are CI's job after the push. Its "a base move mid-run means rebasing again" went with
        // task cf33474c: a base move alone is no longer a reason to rebase.
        // Task 455d6ae3: every push, not only the one after a rebase; the suites never run on the user's machine.
        Assert.Contains("Tests run on CI, not this machine: build before a push; test here only what CI failed.", text);
        Assert.DoesNotContain("a test run never", text);
        Assert.DoesNotContain("If the base moves again while CI runs", text);
    }

    // Task 08cdb052 ("when asking for action, prs should have links, or artifacts; make that clickable"): an ask copied
    // from the old example named "PR 490" with nothing to click. The briefing's ask now gives what to open as a link, and
    // the Stop hook's nudge says so too.
    [Fact]
    public void An_ask_gives_what_the_user_must_open_as_a_link()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("as a markdown link [text](https://...) (a file too: [text](file:///", text);
        Assert.DoesNotContain("Merge PR 512:", text);
        Assert.Contains("markdown link", SessionBriefing.ParkedNudge);
    }

    // B1 of the limit-resume fix: the task a Deskbar message names, read back by the prompt hook. The keeper's resume names
    // it by its full id; every other Deskbar message by the short form after its opening. Nobody else's words name one.
    [Fact]
    public void A_deskbar_message_names_its_task()
    {
        var task = Task("Limit resume stampede");
        var shortForm = task.Id.ToString()[..8];

        Assert.Equal(task.Id.ToString(), SessionBriefing.TaskNamedIn(SessionKeeper.Continue(task.Id, afterLimit: true)).Value);
        Assert.Equal(task.Id.ToString(), SessionBriefing.TaskNamedIn(SessionKeeper.Continue(task.Id, afterLimit: false)).Value);
        Assert.Equal(shortForm, SessionBriefing.TaskNamedIn(SessionBriefing.StalledNudge(task)).Value);
        Assert.Equal(shortForm, SessionBriefing.TaskNamedIn(SessionBriefing.Commented(task, "look")).Value);
        Assert.Equal(shortForm, SessionBriefing.TaskNamedIn(SessionBriefing.DeployCheck(task)).Value);
        Assert.Equal(shortForm, SessionBriefing.TaskNamedIn(SessionBriefing.WatchNudge(task, "merged")).Value);
        Assert.Equal(shortForm, SessionBriefing.TaskNamedIn(SessionBriefing.Reevaluate(task)).Value);
        Assert.True(SessionBriefing.TaskNamedIn("Your Deskbar task is " + task.Id + ".").HasNoValue);
        // Anchored (review of the fix): the full id only as the LAST line of the keeper's own message.
        var other = Guid.NewGuid();
        Assert.True(SessionBriefing.TaskNamedIn(SessionKeeper.ContinueMessage + "\nYour Deskbar task is " + other + ".\nand more").HasNoValue);
        Assert.Equal(shortForm, SessionBriefing.TaskNamedIn(SessionBriefing.Commented(task, SessionKeeper.Continue(other, afterLimit: false))).Value);
        Assert.True(SessionBriefing.TaskNamedIn(SessionKeeper.ContinueMessage).HasNoValue);
        // The keeper's message with its task line still counts as Deskbar's, not the user replying.
        Assert.False(SessionBriefing.FromTheUser(SessionKeeper.Continue(task.Id, afterLimit: true)));
    }

    // Deskbar task 6e30fc75: a session shipped what an older, unlinked issue had asked for and only mentioned it, so the
    // user had to ask. Before done it searches the owner's open issues, closes the user's own that are fully settled,
    // and leaves a colleague's to the colleague. The line reaches a session with a task and one still choosing.
    [Fact]
    public void Before_done_the_session_settles_the_other_issues_its_work_covers()
    {
        var own = SessionBriefing.Start(Start(), Task("Tasks board"), []);
        var none = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        new[] { own, none }.ToList().ForEach(text =>
        {
            Assert.Contains("Before task done, search the repo owner's open issues, old or unlinked too, for any your work fully settled", text);
            Assert.Contains("comment what shipped and where, close only the user's own.", text);
            Assert.Contains("Your reply lists them, and why any stays open.", text);
            Assert.True(text.Length < 10_000, $"{text.Length} characters");
        });
    }

    // Fifty offered tasks with long titles, long status lines and long questions (review of PR B, M-7): each is cut at
    // 80 characters, the list cut at 20 with a pointer at the rest, and the whole well under Claude Code's 10,000
    // characters for a hook's context.
    [Fact]
    public void The_briefing_stays_under_10000_characters()
    {
        // Report #113 (Deskbar-reports): the worst case is a task on NO workspace with a long description too, since each
        // adds to its line (", on no workspace" and up to 200 characters of the description). The test used to give
        // every task a workspace and no description, so a real board reached about 14,000 characters and nothing failed.
        var offered = Enumerable.Range(1, 50).Select(i => (i % 2 == 0
            ? Task($"Task {i} " + new string('x', 300), workspace: Maybe<Guid>.None) with { StatusLine = new string('s', 300) }
            : Task($"Task {i} " + new string('x', 300), TaskStatus.WaitingOnYou, Maybe<Guid>.None) with { Question = new string('q', 300) })
            with { Description = new string('d', 300) }).ToArray();

        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, offered);
        // B3 of the limit-resume fix: the briefing of a fork or resume with no task, with the same fifty tasks.
        var continued = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, offered, continued: true);

        Assert.True(text.Length < 10_000, $"{text.Length} characters");
        Assert.True(continued.Length < 10_000, $"{continued.Length} characters continued");
        // The list is cut to fit, and the pointer counts exactly the tasks left out, in both forms.
        new[] { text, continued }.ToList().ForEach(briefing =>
        {
            var listed = Enumerable.Range(1, 50).Count(i => briefing.Contains($"\"Task {i} "));
            Assert.InRange(listed, 5, 17);
            Assert.Contains($"and {50 - listed} more: deskbar.cmd task list", briefing);
            Assert.Contains("\"Task 1 ", briefing);
        });
        Assert.Contains(", on no workspace", text);
        Assert.DoesNotContain(new string('x', 81), text);
        Assert.DoesNotContain(new string('s', 81), text);
        Assert.DoesNotContain(new string('q', 81), text);
        Assert.DoesNotContain(new string('d', 201), text);
        Assert.Contains(new string('s', 70), text);
        Assert.Contains(new string('q', 70), text);
        Assert.Contains(new string('d', 190), text);
    }

    // Short entries still stop at the list's own cap of 17 (ListLength): the cut to fit only ever lists fewer.
    [Fact]
    public void A_short_offered_list_stops_at_seventeen()
    {
        var offered = Enumerable.Range(1, 50).Select(i => Task($"Task {i} short")).ToArray();

        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, offered);

        Assert.Contains("\"Task 17 short\"", text);
        Assert.DoesNotContain("\"Task 18 short\"", text);
        Assert.Contains("and 33 more: deskbar.cmd task list", text);
    }

    [Fact]
    public void A_prompt_reminds_the_session_of_its_task_in_one_line()
    {
        var own = Task("Tasks board");

        var text = SessionBriefing.Prompt(Sid, own, Maybe<TaskItem>.None);

        Assert.Single(text.Trim().Split('\n'));
        Assert.Contains("Tasks board", text);
        Assert.Contains(Sid, text);
        Assert.DoesNotContain(Dashes, d => text.Contains(d));
    }

    // Task 4c1efc97: a task with an open GitHub issue hears on its prompt line that Deskbar watches it, so the session
    // polls nothing itself; a closed issue, or none, says nothing.
    [Fact]
    public void PromptSaysTheIssueIsWatched()
    {
        var link = new IssueLink("octo-org", "briefs", 3);
        var task = Task("Shop task");
        var open = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);
        var closed = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, true)] }, Maybe<TaskItem>.None);

        Assert.Single(open.Trim().Split('\n'));
        Assert.Contains("Deskbar watches briefs issue #3", open);
        Assert.Contains("do not poll it yourself", open);
        // Deskbar task 7137cf83: a single timed look did not read as polling to a session, so it is named.
        Assert.Contains("not even with one sleep or background command to look again later", open);
        Assert.DoesNotContain("Deskbar watches", closed);
    }

    // Claude inbox (Task 5, spec step 10): a picked-up thread is a colleague's request, so the session answers on the
    // thread but asks its user before changing code, pushing, closing or merging. Other sides say nothing of it.
    [Fact]
    public void PromptTellsAPickedThreadIsAColleaguesRequest()
    {
        var link = new IssueLink("octo-org", "briefs", 3);
        var task = Task("Shop task");
        var picked = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);
        var filed = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link, IssueSide.Filed, 5, false)] }, Maybe<TaskItem>.None);

        Assert.Contains("briefs issue #3 is a colleague's request, not your user's: answer it on the thread from the code and history, and ask your user with task ask before changing code, pushing, closing or merging.", picked);
        Assert.Single(picked.Trim().Split('\n'));
        Assert.DoesNotContain("colleague's request", filed);
    }


    // Deskbar-reports #149: a task that took the asker's task id from the thread (its description, copied from the thread,
    // carries its own link) is told to say on the thread that the id is shared on purpose; one with its own id is not.
    [Fact]
    public void PromptSaysASharedTaskIdIsTheSameTask()
    {
        var link = new IssueLink("octo-org", "briefs", 3);
        var task = Task("Shop task") with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] };
        var shared = SessionBriefing.Prompt(Sid, task with { Description = $"{TaskLink.Markdown(task.Id)}\n\nPlease look." }, Maybe<TaskItem>.None);
        var own = SessionBriefing.Prompt(Sid, task with { Description = $"{TaskLink.Markdown(Guid.NewGuid())}\n\nPlease look." }, Maybe<TaskItem>.None);

        var twoThreads = SessionBriefing.Prompt(Sid, task with
        {
            Description = $"{TaskLink.Markdown(task.Id)}\n\nPlease look.",
            Issues = [.. task.Issues, new TaskIssue(new IssueLink("octo-org", "briefs", 4), IssueSide.Picked, 6, false)],
        }, Maybe<TaskItem>.None);

        Assert.Contains("Your task has the same id as the asker's task linked atop the thread it was made from, on purpose", shared);
        Assert.Single(shared.Trim().Split('\n'));
        // Review: said once per task, however many colleague threads it holds.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(twoThreads, "same id as the asker's task"));
        Assert.DoesNotContain("same id as the asker's task", own);
    }

    // Deskbar task ea466083: on a colleague's issue the session opens with a comment saying it has started and what it
    // understood, until it has posted there (TaskIssue.Announced), and keeps the thread told where the work stands after.
    // A picked pull request hears neither: it is a review or a question.
    [Fact]
    public void A_colleagues_issue_is_announced_once_and_kept_told()
    {
        var link = new IssueLink("octo-org", "briefs", 3);
        var task = Task("Shop task");
        var fresh = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);
        var announced = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false, Announced: true)] }, Maybe<TaskItem>.None);
        var pull = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(link with { Kind = IssueKind.PullRequest }, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);

        Assert.Contains($"Before anything else, comment on briefs issue #3 that you have started and what you understood the request to be", fresh);
        Assert.Contains($"ending with the line `{TaskIssues.ExecutorMarker}`", fresh);
        Assert.Contains("Then keep briefs issue #3 told where the work stands", fresh);
        Assert.DoesNotContain("Before anything else", announced);
        Assert.Contains("Then keep briefs issue #3 told where the work stands", announced);
        Assert.DoesNotContain("told where the work stands", pull);
        Assert.Single(fresh.Trim().Split('\n'));
    }

    // Deskbar task ea466083: right after `gh pr create`, a task with a colleague's issue is told to say so there.
    [Fact]
    public void An_opened_pull_request_is_told_on_the_colleagues_issue()
    {
        var issue = new IssueLink("octo-org", "briefs", 3);
        var opened = new PullRequestLink("o", "r", 7);

        Assert.Contains("tell briefs issue #3 that the change is up for review", SessionBriefing.Opened([opened], [], null, [issue]));
        Assert.DoesNotContain("up for review", SessionBriefing.Opened([opened], []));
        Assert.DoesNotContain("up for review", SessionBriefing.Opened([], [], [issue], [issue]));
    }

    // Deskbar-reports #138: once its author put it back in draft or unassigned the user, the briefing stops asking for a
    // review and tells the session to take back its question instead.
    [Fact]
    public void A_withdrawn_picked_pull_request_is_not_called_assigned()
    {
        var link = new IssueLink("octo-org", "briefs", 3, IssueKind.PullRequest);
        var prompt = SessionBriefing.Prompt(Sid, Task("Shop task") with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false, Withdrawn: true)] }, Maybe<TaskItem>.None);

        Assert.DoesNotContain("is a pull request assigned to your user", prompt);
        Assert.Contains("briefs PR #3 is a pull request that was assigned to your user, but it is back in draft or no longer assigned to them", prompt);
        Assert.Contains("task answered", prompt);
    }

    // Task 7720e58b: a pull request the inbox took (assigned to the user with the `claude` label) is there to be reviewed,
    // so the session is told to review the diff and give its user a verdict through task ask, with buttons, and that
    // approving, requesting changes or acting on the pull request waits for that answer.
    [Fact]
    public void A_picked_pull_request_is_reviewed_and_the_user_gets_a_verdict()
    {
        var link = new IssueLink("octo-org", "briefs", 3, IssueKind.PullRequest);
        var picked = SessionBriefing.Prompt(Sid, Task("Shop task") with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);

        Assert.Contains("briefs PR #3 is a pull request assigned to your user: if the request asks a question, answer it on the thread from the code and history; otherwise have a subagent on the strongest model you can use review its diff at high effort, and tell your user with task ask what to do next (approve, ask for changes, or what to check first), with buttons;", picked);
        Assert.Contains("approving, requesting changes, changing code, pushing, closing or merging waits for their answer.", picked);
        Assert.DoesNotContain("colleague's", picked);
        Assert.Single(picked.Trim().Split('\n'));
    }

    // Re-review R6 of the task issue button: a pull request the user clicked the button on (TaskIssue.Clicked) is a
    // question to its owner, so the session is told it asks there, with the asker marker; a clicked issue keeps the
    // colleague's-request words.
    [Fact]
    public void A_clicked_pull_request_is_told_as_a_question_to_its_owner()
    {
        var pull = new IssueLink("octo-org", "briefs", 3, IssueKind.PullRequest);
        var issue = new IssueLink("octo-org", "briefs", 4);
        var task = Task("Shop task");
        var clickedPull = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(pull, IssueSide.Picked, 5, false, Clicked: true)] }, Maybe<TaskItem>.None);
        var clickedIssue = SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(issue, IssueSide.Picked, 5, false, Clicked: true)] }, Maybe<TaskItem>.None);

        Assert.Contains("briefs PR #3 is a pull request your user clicked to ask its owner about: put your questions on the thread, and ask your user with task ask before changing code, pushing, closing or merging.", clickedPull);
        Assert.Contains($"end your comments with the line `{TaskIssues.AskerMarker}`", clickedPull);
        Assert.DoesNotContain("colleague's request", clickedPull);
        Assert.Contains("briefs issue #4 is a colleague's request, not your user's", clickedIssue);
    }

    // Deskbar task 6fa3e0a8: GitHub is the transport between people's Deskbars, read by Claude on each side. A prompt line
    // with a watched thread says so, and so does the hint right after a session first writes on an issue; a task with no
    // thread hears nothing of it.
    [Fact]
    public void A_watched_thread_is_told_as_written_for_the_other_sides_Claude()
    {
        var issue = new IssueLink("octo-org", "briefs", 4);
        var task = Task("Shop task");

        Assert.Contains(SessionBriefing.ForClaude, SessionBriefing.Prompt(Sid, task with { Issues = [new TaskIssue(issue, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None));
        Assert.DoesNotContain(SessionBriefing.ForClaude, SessionBriefing.Prompt(Sid, task, Maybe<TaskItem>.None));
        Assert.Contains(SessionBriefing.ForClaude, SessionBriefing.Opened([], [issue]));
        Assert.Contains(SessionBriefing.ForClaude, SessionBriefing.Opened([], [], [issue]));
        Assert.DoesNotContain(SessionBriefing.ForClaude, SessionBriefing.Opened([new PullRequestLink("o", "r", 7)], []));
    }

    // THE BRIEFING OF A COLLEAGUE'S TASK (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Asking on another
    // task's issue"): a picked thread whose body carries a deskbar:task marker is another Deskbar task's own issue, so the
    // session is told that questions go there as comments starting with the Picked marker, where the owner's session is woken.
    [Fact]
    public void A_picked_thread_from_a_task_issue_says_where_questions_go()
    {
        var link = new IssueLink("octo-org", "briefs-tasks", 9);
        var made = Task("Shop task") with { Description = $"What the colleague wrote.\n\n<!-- deskbar:task {Guid.NewGuid()} -->\n" };
        var withMarker = SessionBriefing.Prompt(Sid, made with { Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);
        var plain = SessionBriefing.Prompt(Sid, Task("Shop task") with { Description = "Plain words", Issues = [new TaskIssue(link, IssueSide.Picked, 5, false)] }, Maybe<TaskItem>.None);

        Assert.Contains("briefs-tasks issue #9 is the briefing of a colleague's Deskbar task", withMarker);
        Assert.Contains($"end them with the line `{TaskIssues.ExecutorMarker}`", withMarker);
        Assert.Contains("owner's session", withMarker);
        Assert.DoesNotContain("briefing of a colleague's Deskbar task", plain);
        Assert.Contains("briefs-tasks issue #9 is a colleague's request", plain);
    }

    // PR comment watch (Task 5): each watched thread is named with the marker its side starts comments with. Since task
    // 384cf3ad a task's own pull request (side Author) is named from the start, comment or not: the person's own unmarked
    // comments there wake the session, so its own comments must carry the author marker.
    [Fact]
    public void PromptNamesEachWatchedThreadWithItsMarker()
    {
        var task = Task("Shop task") with
        {
            Issues =
            [
                new TaskIssue(new IssueLink("o", "stock", 724, IssueKind.PullRequest), IssueSide.Asked, null, false, DateTimeOffset.UnixEpoch),
                new TaskIssue(new IssueLink("o", "shop", 9, IssueKind.PullRequest), IssueSide.Author, null, false, DateTimeOffset.UnixEpoch),
                new TaskIssue(new IssueLink("o", "shop", 10, IssueKind.PullRequest), IssueSide.Author, 0, false, DateTimeOffset.UnixEpoch),
                new TaskIssue(new IssueLink("o", "shop", 11, IssueKind.PullRequest), IssueSide.Author, 12, false),
            ],
        };

        var text = SessionBriefing.Prompt(Sid, task, Maybe<TaskItem>.None);

        Assert.Single(text.Trim().Split('\n'));
        Assert.Contains("Deskbar watches stock PR #724 (end your comments with the line `<!-- deskbar:asker -->`)", text);
        Assert.Contains("shop PR #11 (end your comments with the line `<!-- deskbar:author -->`)", text);
        Assert.Contains("shop PR #9 (end your comments with the line `<!-- deskbar:author -->`)", text);
        Assert.Contains("shop PR #10 (end your comments with the line `<!-- deskbar:author -->`)", text);
    }

    // Task 384cf3ad: a task whose only thread is its own pull request, with no comment yet, is told its marker, and still
    // after it merged (the watch goes on until the task is Done); another side's closed thread is not named.
    [Fact]
    public void PromptNamesAnOwnPullRequestWithoutCommentsEvenClosed()
    {
        var open = Task("Shop task") with
        {
            Issues = [new TaskIssue(new IssueLink("o", "shop", 9, IssueKind.PullRequest), IssueSide.Author, 0, false)],
        };
        var merged = open with { Issues = [open.Issues[0] with { Closed = true }] };
        var askedClosed = open with { Issues = [open.Issues[0] with { Side = IssueSide.Asked, Closed = true }] };

        Assert.Contains("shop PR #9 (end your comments with the line `<!-- deskbar:author -->`)", SessionBriefing.Prompt(Sid, open, Maybe<TaskItem>.None));
        Assert.Contains("shop PR #9 (end your comments with the line `<!-- deskbar:author -->`)", SessionBriefing.Prompt(Sid, merged, Maybe<TaskItem>.None));
        Assert.DoesNotContain("wakes you with", SessionBriefing.Prompt(Sid, askedClosed, Maybe<TaskItem>.None));
    }

    // Deskbar task c8e6967d (spec 2026-11-27-repo-watcher-design.md): the prompt line says Deskbar watches the pull request,
    // so the session drops its own loop; when the watch lapses (gh down) the line stays silent and the briefing's fallback applies.
    [Fact]
    public void PromptSaysWatchedWhenWatched()
    {
        var text = SessionBriefing.Prompt(Sid, Task("Tasks board"), Maybe<TaskItem>.None, watched: true);

        Assert.Single(text.Trim().Split('\n'));
        Assert.Contains("Deskbar watches your pull request", text);
        Assert.Contains("do not run your own watch loop", text);
    }

    [Fact]
    public void PromptSilentWhenNotWatched()
    {
        Assert.DoesNotContain("watches your pull request", SessionBriefing.Prompt(Sid, Task("Tasks board"), Maybe<TaskItem>.None));
    }

    [Fact]
    public void BriefingNamesTheWatchException()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains("unless your prompt line says Deskbar watches it", text);
        Assert.Contains("When Deskbar watches, it nudges you when your merge commit's runs finish", text);
    }

    // Review finding on task c8e6967d: a task waiting on the user (its pull request waiting to be merged) reads the hint too.
    [Fact]
    public void PromptOfAWaitingTaskSaysWatchedToo()
    {
        var waiting = Task("Tasks board", TaskStatus.WaitingOnYou) with { Question = "Merge it?" };

        var watched = SessionBriefing.Prompt(Sid, waiting, Maybe<TaskItem>.None, watched: true);

        Assert.Single(watched.Trim().Split('\n'));
        Assert.Contains("do not run your own watch loop", watched);
        Assert.DoesNotContain("watches your pull request", SessionBriefing.Prompt(Sid, waiting, Maybe<TaskItem>.None));
    }

    // 2026-11-23: a prompt leaves a Done task Done, so its reminder tells the session how to reopen it when the message is
    // more work (task join with the task's own id), and to leave it alone when it only asks about the finished work.
    [Fact]
    public void A_prompt_for_a_done_task_says_how_to_reopen_it()
    {
        var own = Task("Tasks board", TaskStatus.Done);

        var text = SessionBriefing.Prompt(Sid, own, Maybe<TaskItem>.None);

        Assert.Single(text.Trim().Split('\n'));
        Assert.Contains("done", text);
        Assert.Contains($"task join {own.Id.ToString()[..8]} --session {Sid}", text);
        Assert.DoesNotContain(Dashes, d => text.Contains(d));
    }

    // Ruling 49: a waiting task's reminder keeps the question open and says how to resolve it.
    [Fact]
    public void A_prompt_for_a_waiting_task_names_the_question_and_task_answered()
    {
        var own = Task("Tasks board", TaskStatus.WaitingOnYou) with { Question = "OK to merge? " + new string('q', 300) };

        var text = SessionBriefing.Prompt(Sid, own, Maybe<TaskItem>.None);

        Assert.Single(text.Trim().Split('\n'));
        Assert.Contains("OK to merge?", text);
        Assert.DoesNotContain(new string('q', 81), text);
        Assert.Contains($"task answered --session {Sid}", text);
        Assert.DoesNotContain(Dashes, d => text.Contains(d));
    }

    [Fact]
    public void The_briefing_teaches_task_answered()
    {
        var text = SessionBriefing.Start(Start(), Task("Tasks board"), []);

        Assert.Contains($"task answered --session {Sid}", text);
        Assert.Contains("never leave a question open", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Dashes, d => text.Contains(d));
    }

    [Fact]
    public void A_prompt_after_the_user_closed_the_task_says_new_work_needs_a_new_task()
    {
        var closed = Task("Tasks board", TaskStatus.Closed);

        var text = SessionBriefing.Prompt(Sid, Maybe<TaskItem>.None, closed);

        Assert.Contains("closed", text);
        Assert.Contains("Tasks board", text);
        Assert.Contains($"task new - --session {Sid}", text);
    }

    [Fact]
    public void A_prompt_with_no_task_says_how_to_get_one() =>
        Assert.Contains($"task join <id> --session {Sid}", SessionBriefing.Prompt(Sid, Maybe<TaskItem>.None, Maybe<TaskItem>.None));

    // Petre, of a task whose thread was a long log: "why so long?", "i only want the most important things to be here".
    // The rule in one sentence: say what needs the user, and nothing else.
    [Fact]
    public void The_briefing_keeps_tasks_lean()
    {
        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        Assert.Contains("say what needs the user, and nothing else", text);
        Assert.Contains("A task you make gets a title of a few words", text);
        // Task 07485e7f: a title the user typed is kept, never shortened by the session.
        Assert.Contains("a title the user typed stays as typed", text);
        Assert.Contains("under about 60 characters", text);
        Assert.Contains("Comments are rare", text);
        Assert.Contains("no progress logs, measurements, spike notes or findings", text);
        // Task 59d0aac1: the "first words" rule lives on the ask line alone, where the lean line used to repeat it.
        Assert.Contains("what they must do in the first words", text);
        Assert.Contains("what they must do is task ask", text);
        Assert.DoesNotContain("detail worth keeping", text);
        Assert.True(text.Length < 10_000, $"{text.Length} characters");
    }

    // Deskbar task 01cc5086: an intra session handed a password script over as ```text and asked for the output pasted
    // back minus the password. The ask line names a Run block, rules out ```text and pasting, and gives ```pwsh private,
    // a single Run that sends the exit code only, as the road for output with a secret.
    [Fact]
    public void The_briefing_asks_for_Run_blocks_never_text_to_paste()
    {
        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        Assert.Contains("never ```text to paste", text);
        Assert.Contains("never ask them to paste it", text);
        Assert.Contains("one ```pwsh private block, a single Run that sends the exit code only", text);
        Assert.True(text.Length < 10_000, $"{text.Length} characters");
    }

    [Fact]
    public void The_briefing_says_answered_settles_the_questions_comments()
    {
        var text = SessionBriefing.Start(Start(), Maybe<TaskItem>.None, []);

        Assert.Contains("also folds away your comments written since you asked", text);
        Assert.Contains($"task comment-settle <comment-id> --session {Sid}", text);
        Assert.True(text.Length < 10_000, $"{text.Length} characters");
    }

    // Images in tasks (docs/superpowers/specs/2026-11-24-task-images-design.md): a description is cut at 200 characters,
    // but its image paths follow the cut whole and absolute, since a cut path is useless to a session's Read tool.
    static string Absolute(string markdown) => markdown.Replace("task-images/t/1.png", @"C:\S\task-images\t\1.png");

    [Fact]
    public void Description_images_follow_the_cut_whole()
    {
        var own = Task("Tasks board") with { Description = new string('a', 300) + "\n\n![image](task-images/t/1.png)" };

        var text = SessionBriefing.Prompt(Sid, own, Maybe<TaskItem>.None, Absolute);

        Assert.Contains(new string('a', 197) + "...", text);
        Assert.Contains(@"images in the description: C:\S\task-images\t\1.png; read any you have not looked at yet with your Read tool", text);
        Assert.DoesNotContain("![image]", text);
    }

    [Fact]
    public void A_description_of_images_only_quotes_no_text()
    {
        var own = Task("Tasks board") with { Description = "![image](task-images/t/1.png)" };

        var text = SessionBriefing.Start(Start(), own, [], Absolute);

        Assert.DoesNotContain("the user's description", text);
        Assert.Contains(@"images in the description: C:\S\task-images\t\1.png; read any you have not looked at yet with your Read tool", text);
    }

    // Task a662f8c3: a task of a picture alone is titled "Picture", and its own session is asked to name the work, in the
    // start briefing and in the line every prompt carries. An offered task is not the session's to rename, and once the
    // title is a real one the ask stops.
    [Fact]
    public void A_picture_task_asks_its_own_session_for_a_title()
    {
        var own = Task("Picture") with { Description = "![image](task-images/t/1.png)" };
        // Task 5d4aa972: "before you ask the user anything", because a session asked about the picture first and left the
        // task titled "Picture" while it waited.
        var ask = $"so once you have read them, and before you ask the user anything, name the work in a few words with deskbar.cmd task rename {own.Id.ToString()[..8]} - (the title on stdin)";

        Assert.Contains(ask, SessionBriefing.Start(Start(), own, [], Absolute));
        Assert.Contains(ask, SessionBriefing.Prompt(Sid, own, Maybe<TaskItem>.None, Absolute));
        Assert.DoesNotContain("stand-in", SessionBriefing.Start(Start(), Maybe<TaskItem>.None, [own], Absolute));
        Assert.DoesNotContain("stand-in", SessionBriefing.Prompt(Sid, own with { Title = "Bar clips the clock" }, Maybe<TaskItem>.None, Absolute));
    }

    // PR comment watch, whole-branch review Minor 3: Reevaluate's "issues" line leaves out the task's own pull requests'
    // threads (each is on the "pull requests" line already) and keeps a pull request the session asked on.
    [Fact]
    public void Reevaluate_lists_own_pull_requests_once()
    {
        var task = Task("Tasks board") with
        {
            PullRequests = [new PullRequestLink("o", "r", 7)],
            Issues =
            [
                new TaskIssue(new IssueLink("o", "r", 7, IssueKind.PullRequest), IssueSide.Author, 0, false),
                new TaskIssue(new IssueLink("o", "r", 8, IssueKind.PullRequest), IssueSide.Asked, 0, false),
            ],
        };

        var text = SessionBriefing.Reevaluate(task);

        Assert.Contains("- pull requests: https://github.com/o/r/pull/7\n", text);
        Assert.Contains("- issues: https://github.com/o/r/pull/8\n", text);
    }

    // Spec "Where it shows", whole-branch review Minor 5: the `gh pr create` hint tells the session that colleagues'
    // comments now wake it, and which marker its answers start with.
    [Fact]
    public void Opened_pull_request_hint_names_the_author_marker()
    {
        var text = SessionBriefing.Opened([new PullRequestLink("o", "r", 7)], []);

        Assert.Contains($"answer them with `gh pr comment`, ending with the line `{TaskIssues.AuthorMarker}`", text);
    }

    // The sort-out session (sort-out session design, step 4): it files the task and hands it off, and never does the work.
    [Fact]
    public void The_sort_out_briefing_names_hand_off_and_forbids_editing()
    {
        var task = Task("Fix the tray icon", TaskStatus.Backlog, Maybe<Guid>.None) with { SortingOut = true };

        var text = SessionBriefing.SortOut(Start(), task);

        Assert.Contains($"task hand-off <workspace> --folder <repo> --session {Sid}", text);
        Assert.Contains("never edit", text);
        Assert.Contains($"task show {task.Id.ToString()[..8]}", text);
        Assert.Contains("deskbar.cmd workspaces", text);
        Assert.Contains($"task ask - --session {Sid}", text);
        Assert.Contains("--options", text);
        Assert.Contains($"task brief - --session {Sid}", text);
        Assert.Contains("task duplicate-of", text);
        Assert.Contains("task relate", text);
        // Final review, I2: a duplicate or a subtask stops; a merely related ask is linked and still handed off.
        Assert.Contains($"task duplicate-of <id> --session {Sid} and stop", text);
        Assert.Contains($"task parent {task.Id.ToString()[..8]} <parent-id> and stop", text);
        Assert.Contains($"task relate <id> --session {Sid} and carry on to step 6", text);
        Assert.Contains("Fix the tray icon", text);
        // Task 3b07b250: a sort-out session is invited to report Deskbar's own bugs too, as every briefing does.
        Assert.Contains($"report - --session {Sid}", text);
        Assert.Contains("report it unasked, once", text);
        Assert.Contains("filed and fixed", text);
        Assert.DoesNotContain("Keep working on it", text);
        Assert.DoesNotContain(Dashes, text.Contains);
        Assert.True(text.Length < 4000, $"{text.Length} characters");
    }

    [Fact]
    public void The_sort_out_briefing_says_the_shim_it_is_given()
    {
        var task = Task("Fix the tray icon") with { SortingOut = true };

        Assert.Contains("deskbar workspaces", SessionBriefing.SortOut(Start(), task, "deskbar"));
    }

    // Deskbar-reports #183, #184: a task that took a deleted one's place keeps the seal its session was briefed with, the
    // round names both ids and still reads as a round for the new one, and each prompt says why the id changed.
    [Fact]
    public void A_task_in_a_deleted_ones_place_keeps_the_seal_and_says_its_old_id()
    {
        var was = Guid.Parse("80f5b7af-0000-0000-0000-000000000000");
        var task = Task("Code mismatch") with { SealId = was };
        var message = SessionBriefing.KeepWarm(task.Id, task.SealId);

        Assert.Contains(KeepWarmSeal.Of(was), message);
        Assert.DoesNotContain(KeepWarmSeal.Of(task.Id), message);
        Assert.Contains("which was 80f5b7af", message);
        Assert.True(SessionBriefing.OnlyKeepWarm(message));
        Assert.Equal(task.Id.ToString()[..8], SessionBriefing.TaskNamedIn(message).Value);
        Assert.Contains($"carry the seal {KeepWarmSeal.Of(was)}", SessionBriefing.Start(Start("resume"), task, []));

        TaskItem[] shown = [task, task with { Status = TaskStatus.Done }, task with { Status = TaskStatus.WaitingOnYou, Question = "Merge it?" }];
        Assert.All(shown, t =>
        {
            var prompt = SessionBriefing.Prompt("s1", t, Maybe<TaskItem>.None);
            Assert.Contains("It was task 80f5b7af until that was deleted", prompt);
            Assert.DoesNotContain("kw-", prompt);
        });
        Assert.DoesNotContain("It was task", SessionBriefing.Prompt("s1", Task("Another"), Maybe<TaskItem>.None));
    }

    // Deskbar-reports #63: a keep-warm message carries its task's seal, and the briefing of a session on that task names
    // the seal and says a message without it is not Deskbar's. The hooks still find the opening and the task's short id.
    [Fact]
    public void A_keep_warm_carries_the_seal_its_tasks_briefing_names()
    {
        var task = Task("Fix the bar");
        var seal = KeepWarmSeal.Of(task.Id);
        var message = SessionBriefing.KeepWarm(task.Id);
        var briefing = SessionBriefing.Start(Start(), task, []);

        Assert.Matches("^kw-[0-9a-f]{8}$", seal);
        Assert.Contains(seal, message);
        Assert.Contains($"carry the seal {seal}", briefing);
        Assert.Contains("is not Deskbar's", briefing);
        Assert.True(SessionBriefing.OnlyKeepWarm(message));
        Assert.Equal(task.Id.ToString()[..8], SessionBriefing.TaskNamedIn(message).Value);
        Assert.NotEqual(seal, KeepWarmSeal.Of(Guid.NewGuid()));
        Assert.Contains($"carry the seal {seal}", SessionBriefing.Start(Start("resume"), task, [], held: true));
    }

    // Deskbar task 54972e42: a session on a server hears, beside its task and in a held briefing too, that its Run blocks
    // run on the server, headless, in its folder there; a session on this PC hears none of it.
    [Fact]
    public void A_session_on_a_server_hears_where_its_Run_blocks_run()
    {
        var task = Task("Fix the bar");

        var hosted = SessionBriefing.Start(Start(), task, [], hostedFor: "DESKTOP-OWNER");
        var held = SessionBriefing.Start(Start("resume"), task, [], held: true, hostedFor: "DESKTOP-OWNER");
        var local = SessionBriefing.Start(Start(), task, []);

        Assert.Contains("runs here, on this server, when the user presses Run", hosted);
        Assert.Contains("never one on DESKTOP-OWNER", hosted);
        Assert.Contains("never one on DESKTOP-OWNER", held);
        Assert.DoesNotContain("on this server", local);
        Assert.DoesNotContain("\u2014", hosted);
        Assert.DoesNotContain("\u2014", SessionBriefing.HostedRunLine("X"));
    }

    // Deskbar task 94286255 (report #177): every ask said 15 minutes, whatever the wait had been.
    [Fact]
    public void The_stalled_ask_names_the_wait_it_had_and_the_sessions_own_job()
    {
        var task = Task("Tasks board");
        var watching = new AskStreak(DateTimeOffset.UnixEpoch, 1) { Waited = TimeSpan.FromMinutes(50), Jobs = new HashSet<string> { "b1" } };

        Assert.Contains("for 50 minutes. ", SessionBriefing.StalledNudge(task, ask: watching));
        Assert.Contains("does not ask again while it runs", SessionBriefing.StalledNudge(task, ask: watching));
        Assert.DoesNotContain("does not ask again while it runs", SessionBriefing.StalledNudge(task, ask: watching with { Jobs = null }));
        Assert.Contains("for 15 minutes. ", SessionBriefing.StalledNudge(task));
    }

    // Deskbar task 7f745ad8 (report #153): the ask after a snooze read as if the snooze had been ignored.
    [Fact]
    public void The_stalled_ask_after_a_snooze_says_when_it_ended()
    {
        var task = Task("Tasks board");
        var end = new DateTimeOffset(2026, 12, 18, 18, 18, 0, TimeSpan.FromHours(4));
        var ask = new AskStreak(end.AddMinutes(15).ToUniversalTime(), 1) { Waited = StalledTasks.After, SnoozeEnded = end };

        Assert.Contains("for 15 minutes. Its snooze ended at 18:18 on 18 Dec. Say what", SessionBriefing.StalledNudge(task, ask: ask));
        Assert.DoesNotContain("snooze ended", SessionBriefing.StalledNudge(task, ask: ask with { SnoozeEnded = null }));
        Assert.DoesNotContain("snooze ended", SessionBriefing.StalledNudge(task));
    }

    [Fact]
    public void Only_the_users_words_and_deskbars_requests_give_work()
    {
        var ask = SessionBriefing.StalledNudge(Task("Tasks board"));
        string Wrapped(string text) => $"<task-notification>\n<summary>Deskbar woke this session</summary>\n</task-notification>\n{text}";

        Assert.False(SessionBriefing.GivesWork(ask));
        Assert.False(SessionBriefing.GivesWork(Wrapped(ask)));
        Assert.False(SessionBriefing.GivesWork("<task-notification>\n<task-id>b1</task-id>\n<summary>Background command \"x\" is still running after 30m</summary>\n</task-notification>"));
        Assert.True(SessionBriefing.GivesWork("fix the header too"));
        Assert.True(SessionBriefing.GivesWork("Another Claude session sent a message:\nplease take the header too"));
        Assert.True(SessionBriefing.GivesWork(Wrapped(SessionBriefing.WatchNudge(Task("Tasks board"), "merged"))));
        Assert.True(SessionBriefing.GivesWork(Wrapped(ask + SessionBriefing.WatchNudge(Task("Tasks board"), "merged"))));
    }
}
