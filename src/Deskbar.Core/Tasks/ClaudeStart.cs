using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tasks;

// THE PURE HALF OF STARTING A CLAUDE SESSION FROM A TASK: what the session is told first, which folder it starts in,
// and the command that puts a Windows Terminal window on it. Design:
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md. Nothing here starts a process or touches a
// disk, so every rule is a test; the Windows side (ClaudeCli, ProgramStarter) does the starting.
public static class ClaudeStart
{
    // Claude Code takes a first message of about this size comfortably on a command line; a long title must not
    // push the ask to join the task off the end, so the title and status line are what get cut (see FirstMessage).
    const int MaxMessage = 1000;

    // `<repo>\.claude\worktrees\<topic>`: this repo's convention for a topic's worktree. Either slash, any case.
    static readonly Regex WorktreeMarker = new(@"[\\/]\.claude[\\/]worktrees[\\/]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The first message of a new session, exactly: <c>Deskbar task &lt;id&gt;: &lt;title&gt;</c>, the status line when
    /// there is one, then the ask to join. Cut to 1000 characters; the last line is built first and kept whole, and the
    /// title and status line are cut to fit in front of it, so the session can always join the task by its full id.
    /// A task with a repeat ends on <see cref="ScheduledRun"/> instead of the plain ask to join.
    /// </summary>
    //
    // A TITLE THAT STARTS WITH A SKILL ("/refresh-pr 245", task 3a872301, ClaudeSkills has the measurements) goes first,
    // on a line of its own, so the session's first message runs that skill: Claude Code reads a leading "/<name>" as the
    // skill and everything after it, these lines included, as its arguments. The rest is as for any task, cut to what
    // is left after that line (itself cut to MaxSkillLine, so the join line always fits).
    // Only when the caller knows Claude Code lists that skill in the start folder (`runsSkill`, review of task 3a872301):
    // a title such as "/logout button does nothing" must never run a command nobody chose.
    //
    // ONLY ON THE TASK'S FIRST SESSION (Deskbar task b3da6664, review). A task that has had a session carries on from its
    // thread (CarryOn) rather than starting its job again: a comment that starts a new session there ("why did CI fail?"
    // on a task titled "/refresh-pr 245" whose session expired) must not rebase and force-push once more before it is
    // even read. The new session can still run the skill itself if the thread says it should.
    //
    // `shortenTitles` is AppState.ClaudeShortensTitles in effect (Deskbar task 07485e7f): off, the first message never asks
    // the session to rename a title the user typed; on, a long one gets the ask (TitleAsk).
    public static string FirstMessage(TaskItem task, bool runsSkill = false, bool shortenTitles = false) =>
        runsSkill && task.Sessions.Count == 0 && ClaudeSkills.SkillOf(task.Title).HasValue ? WithSkill(task, SkillLine(task.Title)) : FirstMessage(task, MaxMessage, shortenTitles: shortenTitles);

    static string WithSkill(TaskItem task, string skill) => skill + "\n\n" + FirstMessage(task, MaxMessage - skill.Length - 2, shorten: false);

    // The skill's line is the title, cut to this many characters (a title is one line, TaskNote.Split).
    const int MaxSkillLine = 300;

    static string SkillLine(string title) => title.Length > MaxSkillLine ? Whole(title, MaxSkillLine) : title;

    static string Whole(string text, int length) =>
        char.IsHighSurrogate(text[length - 1]) ? text[..(length - 1)] : text[..length];

    // WHERE THE COMMAND IS, ON THE JOIN LINE ITSELF (Deskbar-reports #23). A direct-download Deskbar does not put
    // %APPDATA%\Deskbar on the PATH, so a bare `deskbar` only works for a session that the SessionStart briefing has told
    // where the shim is. A session that got no briefing (a background job the hook stayed silent for, filed by that very
    // session) had nothing else to go on: `deskbar` and `deskbar.cmd` were "command not found", and it could not join,
    // update or finish its task. The join line now carries the path the briefing gives, in both shells' spelling, so the
    // first message is enough on its own. The bare name stays first because the Store build does put `deskbar` on the PATH.
    public const string ShimWhere = "; if deskbar is not found, use %APPDATA%\\Deskbar\\deskbar.cmd, in Git Bash \"$APPDATA/Deskbar/deskbar.cmd\"";

    static string FirstMessage(TaskItem task, int maxMessage, bool shorten = true, bool shortenTitles = false)
    {
        var join = task.Repeat
            .Map(repeat => ScheduledRun(task.Id, repeat))
            // `shorten` is off only behind a skill's line (WithSkill), where everything after the skill is its arguments:
            // a "start with the comments" there would be read by the skill as part of its job, so that path keeps the
            // plain line (the join reply still carries the comments' text).
            .GetValueOrDefault((task.Sessions.Count > 0 ? CarryOn(task.Id)
                    : shorten && CommentedBeforeStart(task) ? StartWithComments(task.Id)
                    : $"Join this task (deskbar task join {task.Id}{ShimWhere}) and start on it.")
                + (shorten ? TitleAsk(task, shortenTitles) : ""));
        var head = string.Join("\n", new[] { $"Deskbar task {task.Id}: {task.Title}", task.StatusLine }
            .Where(line => !string.IsNullOrWhiteSpace(line)));
        // The room in front of the last line is the limit less that line and the newline that joins them.
        var room = Math.Max(0, maxMessage - join.Length - 1);
        // A cut between the two halves of a surrogate pair (an emoji) would leave a lone high surrogate, which is not
        // valid text on a command line; step back one so the pair goes whole or not at all.
        var cut = room > 0 && room < head.Length && char.IsHighSurrogate(head[room - 1]) ? room - 1 : room;
        return (head.Length > room ? head[..cut] : head) + "\n" + join;
    }

    // A NEW SESSION ON A TASK THAT HAS HAD ONE READS THE THREAD FIRST (Deskbar task b3da6664). Its earlier sessions can
    // no longer be resumed (or Petre started another by hand), and what they did and what he said since is in the
    // thread. It matters most for the session a comment starts (CommentWake's StartNew: "commenting should wake it up"),
    // whose whole reason to exist is the comment at the end of the thread, but the thread's Start button gets it too,
    // since a new session that ignores the thread redoes or contradicts it. `task join` gives the text of the unsettled
    // comments only (RemoteControl.Tasks.cs, Joined, Deskbar task b4e8c1ca), so the history, settled comments included,
    // is read with `task show`.
    static string CarryOn(Guid id) =>
        $"Join this task (deskbar task join {id}{ShimWhere}). Earlier sessions worked on it: read its thread first "
        + $"(deskbar task show {id}), then carry on, starting with any comment of the user's that has no answer yet.";

    // A FIRST SESSION ON A TASK THE USER COMMENTED ON BEFORE IT STARTED STARTS WITH THOSE COMMENTS (Deskbar task b4e8c1ca).
    // The user added "show held tasks on the chip", wrote "held tasks should be differentiated for why they're being
    // hold - ai limit vs computer resources" in its thread, and two minutes later the first session started with the
    // plain "join and start on it" line. Its join reply listed the comment with no text (fixed in WithFamily too), so
    // the words reached it only because it also ran `task show`; the user saw the session's first steps and could not
    // tell whether it had read them. Saying so in the first message, the session's own prompt, makes the comment part
    // of the job rather than a field in a JSON reply. The user's own comments and the manager's count (the manager
    // writes on the user's behalf); a session's and Deskbar's own lines do not, since no session has run yet to answer.
    // Only unsettled ones: a comment the user folded away asks nothing, and the join reply gives no text for it (Joined).
    static bool CommentedBeforeStart(TaskItem task) =>
        task.Comments.Any(c => (c.SessionId.HasNoValue || c.ByManager) && c.Settled.HasNoValue);

    static string StartWithComments(Guid id) =>
        $"Join this task (deskbar task join {id}{ShimWhere}) and start on it. It has comments from before it started: "
        + "read them in the thread of the join's reply first, and start with what they ask.";

    // A TITLE THE USER TYPED IS ASKED TO BE REPLACED ONLY WHEN HE CHOSE THAT (Deskbar task 07485e7f; the user: "i don't
    // like automatic naming of tasks; if i gave it a title, keep it so i recognize the task", then "make keeping titles an
    // option"). Task e487e2e6 asked the first session of a task whose title ran past 60 characters to give it a few words
    // of its own (ShortenTitle below), because a dictated title filled nine lines of the page head. It cost the user more
    // than it saved: within seconds of adding a task its title changed to words he never typed, and the line moved in the
    // list (task 517b54c2, "New task vanishes after adding"). So the ask is now a setting, AppState.ClaudeShortensTitles,
    // OFF by default: `shortenTitles` is false and a typed title is never asked to change, however long. The page head's
    // height is not the ask's job either way: PageTitleBlock shows two lines at most and unfolds on a click.
    // SessionBriefing's "lean" line tells every session a typed title stays unless its first message asks for a shorter
    // one, so a session not started by Deskbar leaves it alone either way. TaskItem.FirstWords stays: a session the user asks in so many words to rename his task still goes through TaskBoard.Rename, which keeps
    // his words as the chat's first message.

    // A TITLE LONGER THAN THIS IS A REQUEST, NOT A NAME (task e487e2e6): the user starts a session by typing his whole
    // request, often two or three dictated sentences, as the task's title. 60 is the length the briefing calls a phrase
    // ("under about 60 characters", the status line). Only read when the setting above is on.
    const int LongTitle = 60;

    // The sentence that asks for a short title, after the join line and part of the line that is kept whole, so it counts
    // in the 1000 characters and the title is what gets cut. After the join, not before: Deskbar records the session on the
    // task a moment after the start (JoinStarted), the session's own join at once, and TaskBoard.Rename keeps the user's
    // words (TaskItem.FirstWords) only on a task a session has joined. The title goes on stdin, as `rename` takes any text
    // with `-` (and as SessionBriefing.StandInTitle already tells a session to do for a picture's title). Not said for a
    // skill's title (WithSkill: the skill needs its own text) nor for a scheduled run (its title names its job).
    static string ShortenTitle(Guid id) =>
        $" Once joined, first give it a title of a few words: deskbar task rename {id} - (the title on stdin). "
        + "Deskbar keeps the user's words as the chat's first message.";

    // THE TITLE ASK, IF ANY, THAT ENDS THE JOIN LINE: a task of pictures alone, still titled "Picture" or "Pictures"
    // (TaskImages.HasStandInTitle), is asked to be named; a long title is asked to be shortened only with the setting on
    // (`shortenTitles`, task 07485e7f) and when it is not already short at the source.
    static string TitleAsk(TaskItem task, bool shortenTitles) =>
        TaskImages.HasStandInTitle(task.Title, task.Description) ? NameStandIn(task.Id)
        : shortenTitles && task.Title.Length > LongTitle && !ShortAtTheSource(task) ? ShortenTitle(task.Id)
        : "";

    // A TITLE A SESSION ALREADY KEPT SHORT IS NOT ASKED AGAIN (Deskbar task b329f56a). `task new`, `later`, `subtask` and
    // `add --session` take the first line of a session's text as the title (at most TaskText.SessionTitleLimit, 80) and
    // the brief below it as the description. Such a task's title is a name, not a request, even past LongTitle's 60, and
    // ShortenTitle's "Deskbar keeps the user's words" would be wrong for words a session wrote. A task with a
    // description and a title within the session limit is taken as that; a dictated request typed whole as the title,
    // the case LongTitle is for, has no description.
    // A TASK MADE FROM A GITHUB THREAD IS NOT ASKED EITHER (Deskbar task a642523f): its title is the thread's own title
    // behind the thread's name (InboxRules.TaskTitle), a colleague's name for the work and not the user's dictated
    // request, so "Deskbar keeps the user's words" would be wrong, and a session renaming it to a few words would drop the
    // name that tells the board the task came in from GitHub.
    static bool ShortAtTheSource(TaskItem task) =>
        task.Issues.Any(i => i.Side == IssueSide.Picked)
        || (!string.IsNullOrWhiteSpace(task.Description) && task.Title.Length <= TaskText.SessionTitleLimit);

    // A TASK OF PICTURES ALONE IS ASKED TO BE NAMED IN ITS FIRST MESSAGE (task 5d4aa972, the user: "why didn't it rename
    // the task from the screenshot?"). Task a662f8c3 put that ask only in the hook's briefing (SessionBriefing.StandInTitle),
    // as the last clause of the long "Your task is ..." line, and a session on the team server read the picture, drafted a
    // brief from it and asked the user to correct it, all under "Picture": the instruction it followed was its repository's
    // CLAUDE.md and the first message, not a trailing clause of hook context. The first message is the session's own
    // prompt, the place a long title's ask (ShortenTitle) sits when that setting is on, so the picture's ask goes
    // there too, and "first", so the bar and the list show what the work is from the first turn on, not after the
    // user's first answer. No "Deskbar keeps the user's words" here: "Picture" is Deskbar's stand-in, not the user's
    // words, and TaskBoard keeps none for it (TaskBoard.Rename, FirstWords).
    static string NameStandIn(Guid id) =>
        $" Its title only stands in for its pictures, so once joined, read them and first give the task a title of a few words naming the work: deskbar task rename {id} - (the title on stdin).";

    // THE LAST LINE OF A SCHEDULED RUN'S FIRST MESSAGE (task 0b78269e, spec
    // docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run starts"). Nobody is watching a run: the
    // schedule starts it quietly, so the session has to be told it is one, with the schedule's own words so it knows how
    // often it comes round. What it says: join, do what the description says (the title alone is rarely the job), one
    // comment only when there is something to report (an hourly check that found nothing would otherwise fill the
    // thread), finish with `task done`, which for a recurring task ends the run and puts it to sleep until the next, and
    // ask only when the user must act. A question an earlier run left open no longer holds the runs back (Deskbar task
    // 91dbb922), so this run may meet one: it is the user's to answer, and asking it again would only move it. It is the line that is
    // kept whole, so it stays well under the 1000-character cap with any schedule's label.
    //
    // Two more things it says (final review, item 2). `task join` replies without the text of settled comments
    // (RemoteControl.Tasks.cs, Joined), and a run has no way to tell what the last run already answered, so a run that a
    // comment of Petre's started (CommentWake) reads the whole thread with `task show` first and answers anything posted
    // since the last run, before the description's job. And it leaves no background job or monitor running when it finishes: Claude Code
    // lists a session with one busy, and SessionKeeper.Stops only stops an idle run, so it would stay alive, and every
    // later occurrence would have to end it first, or skip while it looks at work (RecurringRuns.PresenceOf).
    const string ScheduledRunWords = "This is a scheduled run of a recurring task (";

    /// <summary>
    /// Whether a prompt is the first message of a recurring task's run. Nobody typed it, so it is no answer to a question
    /// an earlier run left open (Deskbar task 91dbb922, RemoteControl.TheUserTyped).
    /// </summary>
    public static bool IsScheduledRun(string prompt) => IsStartPrompt(prompt) && prompt.Contains(ScheduledRunWords, StringComparison.Ordinal);

    static string ScheduledRun(Guid id, TaskRepeat repeat) =>
        $"{ScheduledRunWords}{repeat.Schedule.Label}). Join it (deskbar task join {id}{ShimWhere}), "
        + $"then read its thread (deskbar task show {id}) and answer any comment posted since the last run before "
        + "doing what its description says. Comment once with the result only if there is something to say, and finish "
        + "with deskbar task done. Do not leave a background job or monitor running when you finish: it can hold up the "
        + "next run. Use deskbar task ask only when the user must act; leave an earlier run's open question as it is.";

    // THE MODEL A TASK SESSION RUNS ON (design docs/superpowers/specs/2026-11-25-session-model-pick-design.md). Deskbar
    // names it on every start, so a task session never runs on whatever `~/.claude/settings.json` holds that day:
    // Petre's "give each claude session best model for the job, never default". One change of that setting used to
    // move every task session to the dearest model without anyone choosing it. Opus is what a week of his task
    // sessions ran on (measured, 99% of their usage), so it is what an unset choice means.
    public const string DefaultModel = "opus";

    // What `--model` takes: an alias ("opus", "sonnet", "fable") or a model's full name ("claude-opus-5-5", with a
    // "[1m]" suffix at most). Anything else, a space or a leading dash above all, could be read by `claude` as another
    // argument, so it is refused before it reaches a command line.
    static readonly Regex ModelName = new(@"^[A-Za-z0-9][A-Za-z0-9._\-\[\]]{0,63}$", RegexOptions.Compiled);

    /// <summary>A model name as `--model` takes it, trimmed, or why it is not one.</summary>
    public static Result<string> Model(string given) =>
        ModelName.IsMatch(given.Trim())
            ? given.Trim()
            : Result.Failure<string>($"'{given}' is not a model name. Give an alias such as opus, sonnet or fable, or a model's full name.");

    // REMOTE CONTROL STAYS OFF FOR A TASK SESSION (task 1c9eefdf, Petre: "manager session should have remote control
    // on; others should not"). Only the manager is meant to show up in the Claude phone app (ManagerSession.StartArguments
    // turns it on there); a dozen task sessions in that list bury it. `claude` has no --no-remote-control, so the start
    // hands it a settings layer that says false. Read from claude 2.1.332's own code and probed the same day:
    //  * remoteControlAtStartup is looked up in policy, then --settings, then ~/.claude/settings.json, and a FALSE from
    //    any of them always counts while a true from --settings does not (a probe with --settings true and the user's
    //    file false got no bridge). So this false wins over a user-level true and over Anthropic's own default-on.
    //  * Project and local settings files cannot turn it on, which is why the manager gets the --remote-control flag.
    //  * It cannot be done on a RESUME: any flag on `claude --bg --resume` starts a forked copy under a new id (probed
    //    again here), and a resumed session reattaches the Remote Control bridge it had before. A session started
    //    with Remote Control on keeps it until its task is finished; only new starts are covered. (Except a session with
    //    no background job on this machine, which takes flags and keeps its id: FirstResume.)
    public const string RemoteControlOff = """{"remoteControlAtStartup":false}""";

    // A TASK SESSION SIGNS WITH ITS MODEL, NOT CLAUDE CODE (Deskbar task d9c2b62c, Petre: "all prs and claude-made items
    // should carry model name and version, opus5.5, not generated with claude code"; a colleague's pull request had ended
    // with "Generated with Claude Code"). Claude Code adds that footer to pull requests, and a Co-Authored-By trailer to
    // commits, through a system reminder built from the `attribution` setting (the older includeCoAuthoredBy turns on
    // its defaults). A personal CLAUDE.md that says otherwise does not reach a colleague's machine, so the start brings
    // its own setting. Its text cannot carry the model's name: Deskbar passes an alias ("opus"), the alias moves to a new
    // version on its own, and /model can switch a running session. So the text names what to write, and the session,
    // which knows its own model, writes it. Probed 2026-12-14 on IT-PC094 (user settings includeCoAuthoredBy true,
    // `claude -p --model haiku --settings` with this attribution): the reminder said "End git commit messages with:
    // *<your model ...>*", the --settings layer won over the user's file, and the session's last line was "*haiku5.5*".
    // Not on the investigators (MemoryInvestigator, UsageInvestigation): they open no pull request and commit nothing.
    /// <summary>
    /// The attribution a task session's commits and pull requests end with: one italic line with the model's short name
    /// and version, such as <c>*opus5.5*</c> (see above). The angle brackets mark what the session fills in.
    /// </summary>
    public const string ModelSignature = "*<your model's short name and version, such as opus5.5>*";

    /// <summary>
    /// The settings layer a task session starts and moves with: Remote Control held off (<see cref="RemoteControlOff"/>)
    /// and the commit and pull request attribution set to <see cref="ModelSignature"/>, which replaces Claude Code's
    /// "Generated with Claude Code" footer and its Co-Authored-By trailer.
    /// </summary>
    public const string TaskSettings =
        $$$"""{"remoteControlAtStartup":false,"attribution":{"commit":"{{{ModelSignature}}}","pr":"{{{ModelSignature}}}"}}""";

    // EVERY SESSION DESKBAR STARTS COMPACTS AT 400K (task bb2edec8, 2026-11-29; it replaced the 200K of task 1dd62279).
    // On the 1M-window models Claude Code compacts on its own only near 967K tokens, so before PR 765 Deskbar's sessions
    // sat at 200K to 495K uncompacted. The first window, 200K, came from a replay of three days of transcripts priced in
    // API dollars (task c14566d4), where a cache read costs a tenth of a write and a long conversation re-read on every
    // call adds up. But the limit Petre runs into is the subscription's 5-hour meter, not dollars, and the meter does
    // not price tokens the way the API does. Fitted against seven meter readings on 2026-11-29 (task 2da30d5d): the
    // meter rises about 9.7% per million tokens WRITTEN to the cache, and cache reads fit at zero (66M reads moved it
    // about 3%). Under that meter a large conversation costs little to carry and compaction is what costs: at 200K it
    // fired near 167K and came back near 100K, so a busy session rewrote about 100K every 4 to 15 minutes, a fifth of
    // all writes in the burst after the 13:18 reset. Running on to 400K replaces most of those rewrites with reads.
    // What still costs at any window: a big session left idle past the cache's lifetime reloads its whole size on the
    // next call, and that cold wake is handled separately, by compacting before the resume (ResumeCompaction, for an
    // Opus or Fable session whose last call was at least 150K; ManagerCompaction for the manager), not by keeping the
    // window small. A cold Sonnet or Haiku session is not compacted first (ResumeCompaction.CheaperModelOnly), so one
    // that grew to 400K reloads up to 400K when it wakes; Opus is the default model, so that is the rare case. The
    // 20-second pause while a session compacts now comes about half as often.
    //
    // Why 400K fits (checked 2026-11-29 with claude 2.1.332): Opus 5.5, Fable 5.2, Sonnet 5.5 and Haiku 5.5 all have a
    // 1M-token window, so 400K is well inside each and leaves room for the compaction call itself. `--autocompact`
    // takes "auto, or at least 100k" with no upper bound (400000, 1000000 and 5000000 all ran), and a window larger
    // than the model's is capped to the model's own limit (claude's own message: "capped to model limit of"), so a
    // session someone starts on an older 200K model, such as Haiku 4.5, simply compacts at that model's usual point.
    //
    // Why the flag, and only on a start (measured 2026-11-29 with claude 2.1.332, a probe session on haiku, when the
    // window was still 200K; the value does not change any of it):
    //  * `--autocompact <window>` reaches the session's own process: the daemon starts it with the same arguments.
    //  * A bare `claude --bg --resume <id>` brings it back by itself: the daemon saves a start's options in
    //    ~/.claude/jobs/<short id>/state.json and the resumed process ran with `--autocompact 200000 --model haiku`. A
    //    resume that carries a message (a wake, `-- "reply ok"` in the probe) came back with it too, under the same id. So
    //    the resumes (ClaudeSessions.ResumeArguments, ManagerSession.ResumeArguments) need nothing, which is as well,
    //    because any flag on a resume forks the session under a new id (RemoteControlOff above), unless this machine has no
    //    job of it, and then the flags are needed (FirstResume). A session started
    //    before this change keeps Claude Code's own window until its task ends.
    //  * EXCEPT right after a stop (task 07603ada, measured 2026-12-06 with claude 2.1.332): a bare resume 0 or 1 seconds
    //    after `claude stop` returned forked a copy anyway, and the copy's state.json kept only `--model opus`, no
    //    window, no name, Remote Control back to the default. That is how 25 of 43 resumed sessions on 11-29 lost
    //    their model and their 400K window. So every stop Deskbar follows with a resume waits ResumeAfterStop first.
    //  * CLAUDE_CODE_AUTO_COMPACT_WINDOW set for `claude --bg` does NOT reach the session: the daemon, already running,
    //    starts it with its own environment (the probe's `echo` printed it empty). That rules out the env var.
    // A constant rather than a Manage setting: the number came from a measurement and nobody is meant to tune it; the
    // Manage page grows only for a choice someone actually makes. The manager compacts sooner, at 100K
    // (ManagerSession.AutoCompactWindow), because it reads the board afresh every turn.
    public const string AutoCompactWindow = "400000";

    // THE WAIT BETWEEN A STOP AND THE RESUME AFTER IT (task 07603ada). `claude stop` returns before Claude Code is done
    // with the session: a bare `claude --bg --resume <id>` sent then is taken for a resume of a session that still runs,
    // which starts a COPY under a new id and job. The copy's saved options are only `--model opus` (state.json's
    // respawnFlags): the session's own model, its 400K window (AutoCompact), its name and Remote Control off are gone,
    // and its next wake can switch model and rewrite the whole cache. Measured 2026-12-06 with claude 2.1.332 on a
    // probe session, stop then a bare resume after a gap of: 0 s and 1 s forked; 2, 3, 4, 8 and about 20 s kept the id
    // and the saved options. Nothing measured tells when it is safe (the job's state.json says stopped at once), so it
    // is a fixed wait, more than twice the last gap that forked.
    // Why not flags on every resume instead: any flag on a resume forks the session, however long after a stop (25 s
    // measured), so every resume would become a copy with a new id and a duplicated transcript. Petre chose the wait.
    // Used by ClaudeSessions.StopBeforeResume, which every stop that a resume follows goes through.
    public static readonly TimeSpan ResumeAfterStop = TimeSpan.FromSeconds(5);

    /// <summary>The flag that sets <see cref="AutoCompactWindow"/> on a task session's start.</summary>
    public static IReadOnlyList<string> AutoCompact { get; } = ["--autocompact", AutoCompactWindow];

    /// <summary>
    /// The arguments of `claude` that start a background session on the task: always with <c>--model</c>, the 400K
    /// auto-compaction window (<see cref="AutoCompact"/>), the settings layer (<see cref="TaskSettings"/>), the
    /// session named after the task (<see cref="SessionName"/>), then the first message. A plain `claude --bg --resume`
    /// keeps the model and the window the session started with (measured: it wakes "with its saved options"), so only the
    /// start names them, provided the resume does not follow a stop at once (<see cref="ResumeAfterStop"/>).
    /// </summary>
    public static IReadOnlyList<string> Arguments(TaskItem task, string model, bool runsSkill = false, bool shortenTitles = false) =>
        ["--bg", "--model", model, .. AutoCompact, "--settings", TaskSettings, BypassInCycle, .. NameArgument(task.Title), FirstMessage(task, runsSkill, shortenTitles)];

    // A SESSION ON A SERVER IS TOLD HOW TO COME BACK (Deskbar task baf4e710). Sessions placed on a server that found their
    // task needed the PC that keeps the task list (its infisical, production access, scripts outside the repo) parked the
    // task with "needs Petre's PC" and waited for him to move it. The move exists (`task restart --on here`), and with
    // --after-turn a session can ask for its own. This line, after the join line of a start that goes to a server
    // (HostedStarts), says when and how. It goes past MaxMessage on purpose: the cap keeps the title from pushing the join
    // line off the end, and this line is fixed and short; a command line on Windows takes 32,767 characters.
    /// <summary>The start's arguments with <see cref="OnServerLine"/> after its first message (the last argument).</summary>
    public static IReadOnlyList<string> OnServer(IReadOnlyList<string> arguments, Guid taskId, string owner) =>
        arguments.Count == 0 ? arguments : [.. arguments.Take(arguments.Count - 1), arguments[^1] + "\n" + OnServerLine(taskId, owner)];

    /// <summary>What a session started on a server reads after its join line (see above). <paramref name="owner"/> is the machine name of the PC that keeps the task list.</summary>
    public static string OnServerLine(Guid taskId, string owner) =>
        $"This session runs on a server, not on {owner}, the PC that keeps the task list. If the work turns out to need {owner} "
        + "(its secrets or infisical, production access, a browser sign-in, files outside the repository), do not park the task waiting for it: "
        + $"commit and push what you have, run deskbar task restart {taskId} --on here --after-turn, and end your turn. Deskbar moves this conversation to {owner}.";

    // BYPASS IN THE SHIFT+TAB CYCLE (Deskbar task 423db406; the owner asked for "auto, manual, bypass, etc." on the task's
    // page). claude's own help: "--allow-dangerously-skip-permissions: Enable bypassing all permission checks as an option,
    // without it being enabled by default". The session still starts in the user's own default mode; the flag only puts
    // "bypass permissions" in the cycle Shift+Tab steps through, which is how the page's mode menu switches a running
    // session (ModeSwitch). Without it the cycle has no bypass and the menu's Bypass fails with that reason. Measured
    // 2026-12-06 on Claude Code 2.1.337: a background session started with it cycles auto, manual, accept edits, plan,
    // bypass permissions; one without skips bypass. On the start only, like AutoCompact: the daemon keeps a start's
    // options for its resumes (the flag is in the job's state.json respawnFlags, measured 2026-12-07), and any flag on a
    // resume forks the session under a new id. Where settings disable bypass (permissions.disableBypassPermissionsMode
    // "disable") the flag does not stop the start: a probe session started with both ran its turn (measured 2026-12-07).
    /// <summary>The flag that lets a task session be switched to bypass permissions (see above).</summary>
    public const string BypassInCycle = "--allow-dangerously-skip-permissions";

    // A MACHINE THAT NEVER ACCEPTED THE BYPASS DISCLAIMER (Deskbar task 99dd709f, a screenshot from a colleague's machine).
    // The probe above ran where the disclaimer had long been accepted. Where it never was, `claude --bg` with BypassInCycle
    // starts nothing: it exits with code 1 and says "--bg with bypassPermissions requires accepting the disclaimer first.
    // Run `claude --dangerously-skip-permissions` once interactively." So since the mode menu shipped, every task start
    // on such a machine failed, for a flag that only adds a choice to a menu. The start therefore tries once more without
    // the flag (ClaudeSessions.RunStart): the session starts in the user's default mode as before, and only the mode
    // menu's Bypass is missing for it, which fails with its own reason if picked. Nothing is remembered between starts,
    // because the user may accept the disclaimer at any time, and a failure cached past that would keep the menu short for
    // good (CLAUDE.md: never cache a failure that can succeed later). The cost is one quick failed `claude` per start.

    /// <summary>
    /// Whether a failed start's text is Claude Code's refusal of <see cref="BypassInCycle"/> on a machine that never
    /// accepted the bypass disclaimer (see above), so the start can be tried again with <see cref="WithoutBypass"/>.
    /// Only the word "disclaimer" is matched, so a later Claude Code that rewords the line still gets the retry; the
    /// caller retries only a start that carried the flag, and a wrong match costs one more start without it.
    /// </summary>
    public static bool BypassRefused(string error) =>
        error.Contains("disclaimer", StringComparison.OrdinalIgnoreCase);

    /// <summary>Start <paramref name="arguments"/> with <see cref="BypassInCycle"/> taken out (see <see cref="BypassRefused"/>).</summary>
    public static IReadOnlyList<string> WithoutBypass(IReadOnlyList<string> arguments) =>
        [.. arguments.Where(argument => argument != BypassInCycle)];

    // THE SESSION IS NAMED AFTER ITS TASK (task 3ed1c569, Petre: "title of terminal window should match the title of the
    // task", with a screenshot of a session window titled "◑ deskbar task 7e106e51" over a task called something else).
    // Without a name Claude Code makes one up from the first message, which starts "Deskbar task <id>: ...", and uses it
    // as the terminal's title, in the /resume picker, in the prompt box and in `claude agents`. Two things keep it out of
    // the windows Deskbar opens: Windows Terminal's "Deskbar Claude" profile (suppressApplicationTitle) and, for the
    // console on a machine without Windows Terminal, KeepTitleVariable. A Windows Terminal that has not loaded Deskbar's
    // profile (it reads fragments when it starts) falls back to its default profile and shows Claude's title, and so does
    // any window someone opens on the session by hand (`claude attach`, `claude agents`). `--name` (claude's own help:
    // "Set a display name for this session (shown in the prompt box, /resume picker, and terminal title)") makes the
    // task's title the one Claude Code writes there, and the one every list of sessions shows. The same name on two
    // sessions is allowed: the manager restarts under one fixed `-n` (ManagerSession).
    //
    // Measured 2026-11-27 with claude 2.1.332: `claude --bg "--name=Probe ნაბიჯი title" <message>` printed
    // "backgrounded · 3ee1aedf · Probe ნაბიჯი title", `claude agents --json` listed that name, and the prompt box showed it.
    //
    // The "=" form keeps a title that starts with a dash from being read as another option. The name is the window
    // title's own text (WindowText), so a window shows the same words whichever way it is titled. Only the start names
    // the session: a resume keeps the name it was saved with, and any flag on `--bg --resume` forks the session (see
    // RemoteControlOff), so a task renamed later keeps its first name in Claude Code. A blank title gives no flag, and
    // Claude Code names the session itself as before.
    static IEnumerable<string> NameArgument(string taskTitle) =>
        SessionName(taskTitle) is { Length: > 0 } name ? [$"--name={name}"] : [];

    /// <summary>
    /// The name a task's session is started under: the task's title as its window shows it (first line, cut to 80
    /// characters), without the " · Claude" a Deskbar window adds. Empty for a blank title.
    /// </summary>
    public static string SessionName(string taskTitle) => WindowText(taskTitle);

    /// <summary>
    /// Where to start the session, the likeliest first. A task that has had sessions starts at the REPO of its latest
    /// one (a new session starts at the repo, not in an old worktree, because worktrees are deleted after the merge).
    /// A task with none offers, after its parent's latest repo when it is a subtask (ParentRepo), the repos of every
    /// session of every task on its workspace (a free task matches only free tasks), the most recently used first, then
    /// the folders the workspace's editors have open. The workspace's own folder (Workspace.Folder, task 6edcc65a), when
    /// it has one, comes right after the parent's repo: the user named it, so it beats every guess.
    /// </summary>
    public static IReadOnlyList<string> Folders(TaskItem task, TaskBoard board, IEnumerable<string> editorFolders,
        Maybe<string> workspaceFolder = default, IReadOnlyCollection<string>? hidden = null, bool guessAnyway = false,
        IReadOnlyCollection<string>? neverStartIn = null, IReadOnlyCollection<string>? foreign = null) =>
        // A session in a neverStartIn folder (the sort-out folder) is not where the task lives: the newest session
        // elsewhere answers instead, and with none the task is guessed like a new one. This is NOT `hidden`: that is the
        // user's "Don't offer this" guess list, which never meant an existing task does not live there.
        task.Sessions.Where(s => s.Folder != "" && !IsHidden(s.Folder, neverStartIn) && !IsHidden(RepoOf(s.Folder), neverStartIn)).OrderByDescending(s => s.Joined).FirstOrDefault() is { } latest
            ? [RepoOf(latest.Folder)]
            : NewTaskFolders(task.WorkspaceId, task.ParentId, board, editorFolders, workspaceFolder,
                [.. hidden ?? [], .. neverStartIn ?? []], guessAnyway, foreign);

    static bool IsHidden(string folder, IReadOnlyCollection<string>? hidden) =>
        (hidden ?? []).Any(h => FolderKey(h).Equals(FolderKey(folder), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The folders a task with no session yet would start in (the second half of <see cref="Folders"/>), for a task on
    /// <paramref name="workspaceId"/> under <paramref name="parentId"/>. Also what the add box asks before the task
    /// exists, to list the skills of the workspace on its chip (ClaudeSkills, task 3a872301).
    /// </summary>
    //
    // A subtask's parent repo stays ahead of the workspace's folder: it is the more particular answer (the subtask
    // continues that piece of work), while the workspace's folder is the default for work with no history yet.
    //
    // A WORKSPACE WITH A FOLDER GUESSES NOTHING (Deskbar task fe32c1a1, Petre picked "Always start here": "from then on
    // Claude starts there straight away with no pick list"). Before it the folder only led the list and the guesses
    // followed, so the pick list still opened on every start and a wrong guess could not be got rid of. Now the folder
    // (after a subtask's parent repo, when that differs) is the whole list. To start elsewhere, the row menu's Folders
    // submenu moves the folder or clears it; that submenu lists the guesses even while a folder is set, through
    // <paramref name="guessAnyway"/> (ClaudeTaskActions.OfferedFolders), so there is something to move it to.
    //
    // <paramref name="hidden"/> is Workspace.HiddenFolders, the guesses "Don't offer this" took off the list. They leave
    // every guess, the parent's repo included (a stray parent session in an odd folder is the same stray); the
    // workspace's own folder is never hidden, since the user set it.
    //
    // <paramref name="foreign"/> is MisfiledTasks.ForeignFolders (Deskbar task 1afff19c): folders whose home is another
    // group's workspace. Unlike `hidden` they leave the GUESSES only, never the parent's repo: a subtask continues its
    // parent's work wherever that is filed, and losing the repo there would start it in another folder unasked (review).
    public static IReadOnlyList<string> NewTaskFolders(Maybe<Guid> workspaceId, Maybe<Guid> parentId, TaskBoard board,
        IEnumerable<string> editorFolders, Maybe<string> workspaceFolder = default, IReadOnlyCollection<string>? hidden = null,
        bool guessAnyway = false, IReadOnlyCollection<string>? foreign = null)
    {
        var foreignKeys = (foreign ?? []).Select(FolderKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = workspaceFolder.Where(f => !string.IsNullOrWhiteSpace(f));
        var hiddenKeys = (hidden ?? []).Select(FolderKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var guesses = own.HasValue && !guessAnyway
            ? Enumerable.Empty<string>()
            : board.Tasks
                .Where(other => other.WorkspaceId.Equals(workspaceId))
                .SelectMany(other => other.Sessions)
                .Where(s => s.Folder != "")
                .OrderByDescending(s => s.Joined)
                .Select(s => RepoOf(s.Folder))
                .Concat(editorFolders.Where(f => f != ""));
        return ParentRepo(parentId, board).Where(f => !hiddenKeys.Contains(FolderKey(f)))
            .Concat(own.Map(f => new[] { f }).GetValueOrDefault([]))
            .Concat(guesses.Where(f => !hiddenKeys.Contains(FolderKey(f)) && !foreignKeys.Contains(FolderKey(f))))
            // The first spelling of a folder wins, so the one used most recently is the one shown.
            .DistinctBy(FolderKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The form two folders are compared in, with case ignored: no trailing separator, so "E:\repos\x\" and "E:\repos\x"
    /// are one folder. What NewTaskFolders lists each folder once by, and hides by.
    /// </summary>
    public static string FolderKey(string folder) => folder.TrimEnd('\\', '/');

    // A subtask with no session of its own most likely continues in its parent's repo (subtasks spec,
    // docs/superpowers/specs/2026-11-24-subtasks-design.md, "Making subtasks"), so that repo, from the parent's latest
    // session, leads the list. Nothing for a plain task, or a parent with no sessions or no longer on the board.
    static IEnumerable<string> ParentRepo(Maybe<Guid> parentId, TaskBoard board) =>
        parentId.Bind(p => board.Tasks.TryFirst(t => t.Id == p))
            .Bind(parent => parent.Sessions.Where(s => s.Folder != "").OrderByDescending(s => s.Joined).TryFirst())
            .Map(s => new[] { RepoOf(s.Folder) })
            .GetValueOrDefault([]);

    /// <summary>The repo a worktree folder belongs to: the part before <c>\.claude\worktrees\</c>; any other folder as it is.</summary>
    public static string RepoOf(string folder) =>
        WorktreeMarker.Match(folder) is { Success: true } marker ? folder[..marker.Index] : folder;

    /// <summary>
    /// The Windows Terminal command that opens a NEW window on a background session: the "Deskbar Claude" profile
    /// (TerminalFragment), the folder as its directory, and `claude attach` with the session's short id.
    /// </summary>
    //
    // The folder goes WITHOUT a trailing separator (Task 9): wt reads its own command line, and a folder that ends in a
    // backslash arrives as `"C:\repos\x\"`, whose last backslash escapes the closing quote. A drive's root keeps its
    // own ("C:\"), since "C:" alone means the drive's current folder.
    //
    // <paramref name="claude"/> is the program the terminal runs: the full path of claude.exe when Deskbar found one
    // (ClaudeLocator), so the window works on a machine whose PATH does not lead to it (task dbe25323), and the bare
    // name otherwise, which leaves the finding to Windows Terminal as before.
    public static ProgramLaunch AttachWindow(string shortId, string folder, string title, string claude = "claude") =>
        new("wt.exe", ["-w", "new", "--title", title, "-p", "Deskbar Claude", "-d", Bare(folder), claude, "attach", shortId], Bare(folder));

    /// <summary>
    /// The window Deskbar opens when a folder is still not trusted: a NEW Windows Terminal window running `claude` there,
    /// with Windows Terminal's default profile, so the user answers Claude's trust prompt (and its sign-in, on a machine
    /// where Claude Code never ran) in it. With <paramref name="firstMessage"/> (<see cref="TerminalJoin"/>, a task's
    /// start) that `claude` is the task's own session: once the prompts are answered it joins the task and starts on it.
    /// Without one (the manager, the usage investigation, a workspace's folder) it is plain `claude`.
    /// <paramref name="claude"/> as in <see cref="AttachWindow"/>.
    /// </summary>
    //
    // A TERMINAL THAT KNOWS ITS TASK (Deskbar task f77ad68c; a colleague's first run, "claude session is running without
    // chat understanding"). The window used to run plain `claude` for every caller. On a task's start that left a session
    // with no idea of the task: the colleague accepted the trust prompt there, typed "do it", and Claude answered that it
    // did not know what "do it" referred to, while the task still said "No Claude on it yet". A session in this window is
    // what the user meets after the prompts, so on a task's start it gets the task's join line as its first message.
    public static ProgramLaunch TrustWindow(string folder, string claude = "claude", string? firstMessage = null) =>
        new("wt.exe", ["-w", "new", "-d", Bare(folder), claude, .. Message(firstMessage)], Bare(folder));

    /// <summary>
    /// The first message of a task's session in a terminal Deskbar opens itself (the trust window, the install window):
    /// the join line alone, by the task's id. The session reads the task when it joins.
    /// </summary>
    //
    // Not FirstMessage: that one carries the task's title and status line, free text that goes on `claude --bg`'s own
    // command line. Here it would pass through wt, which splits its command line at every ';', through ProgramStarter's
    // cmd hop, which reads & | < > (see the install script's notes), and into the install script's single-quoted string.
    // This line is a fixed sentence and a GUID, so none of the three can misread it. `task join` prints the task, its
    // title and description included, so the session loses nothing by it.
    // The shim's path (Deskbar-reports #23, see ShimWhere) is said here without ShimWhere's ';', quotes and '$', which
    // wt, the cmd hop and the single-quoted script would each take apart. %APPDATA% survives all three as written: the
    // cmd hop's quoting escapes every '%' (CommandLineQuoting.Quoted), and the session reads it as the variable it names.
    public static string TerminalJoin(Guid taskId) =>
        $"Deskbar task {taskId}. Join this task with deskbar task join {taskId} and start on it. If deskbar is not found, run %APPDATA%\\Deskbar\\deskbar.cmd instead.";

    /// <summary>
    /// Whether a prompt is the first message Deskbar starts a session on a task with: the start prompt ("Deskbar task
    /// &lt;id&gt;: &lt;title&gt;", possibly behind a skill's line, "/refresh-pr 245" and a blank line, WithSkill), or
    /// <see cref="TerminalJoin"/>. Such a prompt is Deskbar's, not words the user gave the session, so it is never handed
    /// to a task's holder (Deskbar task dc117467, TaskService.SaidIn): a second session Deskbar started on a held task has
    /// nothing of the user's to carry.
    /// </summary>
    public static bool IsStartPrompt(string prompt) => StartPrompt.IsMatch(prompt);

    /// <summary>
    /// The task a start prompt (<see cref="IsStartPrompt"/>) names by its full id, none for any other prompt. Read by the
    /// prompt hook to brief a fresh sort-out session (RemoteControl.SortOutStart), which has no task yet when its first
    /// message arrives.
    /// </summary>
    public static Maybe<Guid> StartPromptTask(string prompt) =>
        StartPrompt.Match(prompt) is { Success: true } match && Guid.TryParse(match.Groups["id"].Value, out var id) ? id : Maybe<Guid>.None;

    static readonly Regex StartPrompt = new(
        @"\A\s*(?:/[^\r\n]*\s+)?Deskbar task (?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})[:.]",
        RegexOptions.CultureInvariant);

    static string[] Message(string? firstMessage) => string.IsNullOrWhiteSpace(firstMessage) ? [] : [firstMessage];

    // WITHOUT WINDOWS TERMINAL (task abfe1db8, "win2022"). Windows Server 2022 ships no Windows Terminal, and a colleague's
    // terminal server showed what that did: "Deskbar could not open a terminal in C:\Users\...\repos\stock: Could not
    // start wt.exe ... The system cannot find the file specified." Neither the trust window nor the window on a session
    // could open. So where wt.exe is not installed (HasWindowsTerminal), Deskbar starts claude.exe ITSELF in a console
    // window of its own, the classic one Windows gives any console program, and these two say how.
    //
    // The console's title comes from CreateProcess (STARTUPINFO.lpTitle), since there is no wt to pass --title to and no
    // profile to keep it: CLAUDE_CODE_DISABLE_TERMINAL_TITLE=1 stops Claude Code from retitling the window, which is the
    // job the "Deskbar Claude" profile's suppressApplicationTitle does in Windows Terminal. The title is how Deskbar finds
    // the window again (ClaudeTaskActions.Titled), so it must stay.
    //
    // Measured 2026-11-24 on Windows 11 with a conhost probe: a classic console window reports its CLIENT as its owner
    // (GetWindowThreadProcessId gave cmd's pid, not conhost's), so this window shows as process "claude", which is the
    // name Deskbar expects it by.

    /// <summary>
    /// The console window on a background session, for a machine without Windows Terminal: claude.exe started on
    /// `attach &lt;short id&gt;` in the folder, titled <paramref name="title"/> and kept so.
    /// </summary>
    public static ConsoleLaunch AttachConsole(string shortId, string folder, string title, string claude = "claude") =>
        new(claude, ["attach", shortId], Bare(folder), Maybe.From(title));

    /// <summary>
    /// The trust window for a machine without Windows Terminal: claude.exe in the folder, in a console window, with
    /// Claude Code free to title it as it likes (as the default profile leaves it in Windows Terminal), and the task's
    /// first message when there is one, as in <see cref="TrustWindow"/>.
    /// </summary>
    public static ConsoleLaunch TrustConsole(string folder, string claude = "claude", string? firstMessage = null) =>
        new(claude, Message(firstMessage), Bare(folder), Maybe<string>.None);

    // INSTALLING CLAUDE CODE (task 3641561d, "install claude code when start claude on this doesn't have claude installed").
    // On a machine with no claude.exe, "Start Claude on this" used to end at ClaudeLocator.NotFound: a message box telling
    // Petre (or a colleague) to open PowerShell and paste the installer's one-liner. Deskbar now offers to do that for him
    // in a window he can watch: Windows PowerShell runs Claude Code's official installer, then the claude.exe it installed,
    // in the task's folder, so the sign-in and the folder's trust prompt are answered in the same window (Deskbar never
    // answers either for him, as with TrustWindow). Once he has signed in, "Start Claude on this" works.
    //
    // Why the script is shaped as it is (measured on Petre's machine, 2026-11-24):
    //   * The installer is saved to a file and run with `&`, not piped into `iex` as its own docs show. It ends its failures
    //     with `exit 1`, and an `exit` inside `iex` or a script block closes the whole PowerShell, so the window would
    //     vanish with the reason in it. An `exit` in a script FILE ends only that file.
    //   * It goes as -EncodedCommand (base64 of UTF-16LE): wt splits its command line into commands at every ';' and
    //     ProgramStarter's start goes through cmd, which reads & | < >. Base64 has none of those.
    //   * -ExecutionPolicy Bypass for this one process, because the file is a script and Windows' default policy for
    //     Windows PowerShell refuses scripts. -NoExit keeps the window, and what the installer said, after it finishes.
    //   * Windows PowerShell (powershell.exe), not pwsh: it is on every Windows, Server 2022 included.
    //   * The installer's `claude install` puts claude.exe in %USERPROFILE%\.local\bin, the folder ClaudeLocator always
    //     searches, so the next start finds it without a restart even though that folder may not be on the PATH yet.

    /// <summary>Claude Code's official installer for Windows (its docs' <c>irm https://claude.ai/install.ps1 | iex</c>).</summary>
    public const string InstallerUrl = "https://claude.ai/install.ps1";

    /// <summary>
    /// The PowerShell the install window runs: the official installer, saved to a file and run from it, then the installed
    /// claude.exe in the window's folder so the user signs in and trusts the folder; a clear line when the install failed.
    /// </summary>
    public static readonly string InstallScript = InstallScriptFor(null);

    /// <summary>
    /// <see cref="InstallScript"/> whose claude.exe, once installed, is the task's own session: it gets
    /// <paramref name="firstMessage"/> (<see cref="TerminalJoin"/>), so after the sign-in and the trust prompt it joins the
    /// task and starts on it, instead of waiting for "Start Claude on this" to be chosen again (Deskbar task f77ad68c, see
    /// TrustWindow). None gives the plain script.
    /// </summary>
    // The message goes inside a single-quoted PowerShell string, which ends at a quote: an ASCII quote in it is doubled,
    // PowerShell's own escape inside single quotes. PowerShell also ends such a string at the typographic quotes
    // (U+2018 to U+201B), which are not escaped here, so this takes TerminalJoin's fixed text and never free text.
    public static string InstallScriptFor(string? firstMessage) => ToolSetup.Script([SetupTool.ClaudeCode], null, firstMessage);

    /// <summary>A script as PowerShell's -EncodedCommand takes it: base64 of its UTF-16LE bytes.</summary>
    public static string Encoded(string script) => Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

    // Windows PowerShell's arguments for the install, the same in a Windows Terminal window and in a console.
    static IReadOnlyList<string> InstallArguments(string? firstMessage) => ScriptArguments(InstallScriptFor(firstMessage));

    static IReadOnlyList<string> ScriptArguments(string script) =>
        ["-NoProfile", "-ExecutionPolicy", "Bypass", "-NoExit", "-EncodedCommand", Encoded(script)];

    /// <summary>
    /// The setup window (Deskbar task eb28fb28, ToolSetup): <see cref="InstallWindow"/>'s shape running
    /// <see cref="ToolSetup.Script"/>, which installs every tool in <paramref name="missing"/> for the Windows account and
    /// then runs claude as that script says. The install window is this with Claude Code alone missing.
    /// </summary>
    public static ProgramLaunch SetupWindow(string folder, IReadOnlyList<SetupTool> missing, string? claude = null, string? firstMessage = null) =>
        new("wt.exe", ["-w", "new", "-d", Bare(folder), InstallShell, .. ScriptArguments(Short(ToolSetup.Script(missing, claude, firstMessage)))], Bare(folder));

    /// <summary>The setup window for a machine without Windows Terminal, as <see cref="InstallConsole"/> is the install's.</summary>
    public static ConsoleLaunch SetupConsole(string folder, IReadOnlyList<SetupTool> missing, string? claude = null, string? firstMessage = null) =>
        new(InstallShell, ScriptArguments(Short(ToolSetup.Script(missing, claude, firstMessage))), Bare(folder), Maybe<string>.None);

    // THE SETUP'S COMMAND LINE MUST FIT CMD (review of task eb28fb28). The Store copy starts every window through
    // `cmd /c start`, and cmd refuses a command line over 8191 characters. -EncodedCommand is base64 of UTF-16, about 2.7
    // characters per character of script: the script for all three tools measured 4347 characters, 11592 encoded. So a
    // script whose encoding passes PlainLimit goes gzipped instead, inside a short bootstrap that inflates it and runs it
    // with Invoke-Expression; gzip takes the repetitive PowerShell to about a third. The `iex` is safe here, unlike for
    // Claude Code's installer (see InstallScript): the script itself never calls exit, and the installer it fetches runs
    // from a file with `&`, where an exit ends that file only. A script under the limit (Claude Code alone, the install
    // window of task 3641561d) goes as it always did.
    const int PlainLimit = 6000;

    static string Short(string script) =>
        Encoded(script).Length <= PlainLimit
            ? script
            : "iex ([IO.StreamReader]::new([IO.Compression.GZipStream]::new([IO.MemoryStream]::new([Convert]::FromBase64String('"
              + Gzipped(script)
              + "')), [IO.Compression.CompressionMode]::Decompress), [Text.Encoding]::UTF8).ReadToEnd())";

    /// <summary>The script's UTF-8 bytes, gzipped at the smallest size, as base64 (what <see cref="Short"/> embeds).</summary>
    public static string Gzipped(string script)
    {
        using var buffer = new System.IO.MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.SmallestSize))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(script);
            gzip.Write(bytes, 0, bytes.Length);
        }
        return Convert.ToBase64String(buffer.ToArray());
    }

    /// <summary>The program the install runs in, by the name its window's process has (PowerShell's console is its own).</summary>
    public const string InstallShell = "powershell.exe";

    /// <summary>
    /// The window that installs Claude Code: a NEW Windows Terminal window in the folder, with the default profile's look,
    /// running <see cref="InstallScript"/> in Windows PowerShell. wt passes everything after the program to it, dashes
    /// included (its docs: <c>wt new-tab PowerShell -c Start-Service</c>).
    /// </summary>
    public static ProgramLaunch InstallWindow(string folder, string? firstMessage = null) =>
        new("wt.exe", ["-w", "new", "-d", Bare(folder), InstallShell, .. InstallArguments(firstMessage)], Bare(folder));

    /// <summary>
    /// The install window for a machine without Windows Terminal: the same PowerShell in a console of its own, which
    /// PowerShell titles itself.
    /// </summary>
    public static ConsoleLaunch InstallConsole(string folder, string? firstMessage = null) =>
        new(InstallShell, InstallArguments(firstMessage), Bare(folder), Maybe<string>.None);

    /// <summary>
    /// Whether Windows Terminal's <c>wt.exe</c> can be started: on the PATH (Deskbar's own, then the user's and the
    /// machine's, as ClaudeLocator searches), or as the execution alias Windows Terminal's package puts in
    /// <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c>, which the shell finds even when that folder is not on the PATH.
    /// </summary>
    //
    // The alias is a zero-byte reparse point, and File.Exists answers true for it (measured on this machine). An
    // unpackaged Windows Terminal (a zip or portable copy) is found through the PATH, as wt itself would be.
    // <paramref name="exists"/> answers whether a file exists, so the rule is a test without a disk.
    public static bool HasWindowsTerminal(string? pathVariable, string localAppData, Func<string, bool> exists) =>
        (pathVariable ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.Trim('"'))
            .Where(folder => folder.Length > 0)
            .Append(Path.Combine(localAppData, "Microsoft", "WindowsApps"))
            .Select(folder => Path.Combine(folder, "wt.exe"))
            .Any(exists);

    /// <summary>The variable that stops Claude Code from retitling its console window (see AttachConsole).</summary>
    public const string KeepTitleVariable = "CLAUDE_CODE_DISABLE_TERMINAL_TITLE";

    // The longest title the window is given; the rest of a long title is in the task.
    const int MaxTitle = 80;

    /// <summary>
    /// A session window's title without a task id: the title made safe for wt's command line, then " · Claude". The
    /// manager's window has it (ManagerSession.WindowTitle), found by this exact title; so did a task's window before
    /// the id (see the overload below), and ClaudeTaskActions still finds such a window from an older build by it.
    /// Windows Terminal draws every window from one process, so the title is the only thing that tells them apart; the
    /// "Deskbar Claude" profile's suppressApplicationTitle keeps it.
    /// </summary>
    //
    // wt splits its command line into commands at every ';', so each becomes ','. A leading '-' would be read as one of
    // wt's options, so leading dashes and spaces go. A title can hold line breaks (the editors take Shift+Enter), which a
    // window title cannot show: its first line is used, the one the bar shows. Then the whole is cut to 80 characters,
    // stepping back over a split emoji as FirstMessage does.
    public static string AttachTitle(string taskTitle) => WindowText(taskTitle) + TitleSuffix;

    /// <summary>
    /// The title of the window on a TASK's session: <see cref="AttachTitle(string)"/> with the task's short id before the
    /// suffix, <c>Fix the bar · 8d3cb8a2 · Claude</c>. Deskbar finds the window again by the id (<see cref="NamesTask"/>),
    /// never by the title's words.
    /// </summary>
    //
    // WHY THE ID (task 8d3cb8a2, Petre: "don't we have unique task ids?"). The window keeps the title it opened with (the
    // "Deskbar Claude" profile's suppressApplicationTitle), while the task's title can change under it: since PR 829 a
    // session started on a long title is told to rename the task straight after it joins, seconds after a clicked start
    // opened the window. Found by the task's CURRENT title, that window was then lost: Open Claude opened a second one
    // and closed the first, the task no longer lit up with its terminal in front, and the guards that keep a session
    // alive while its window is open, or wait for Petre to leave it before a restart closes it, no longer saw it. The id
    // never changes, so a window is found whatever the task is called now. It also tells apart two tasks whose titles
    // agree in their first 80 characters, which the words alone could not (TaskOfWindow's OnlyOne).
    //
    // The id goes AFTER the cut, so a long title never pushes it off, and before TitleSuffix, so every session window
    // still ends with " · Claude" (IsSessionWindow, the bar's Claude icon). Eight hex characters, as Petre and the
    // pipe's commands name a task; two open tasks sharing them is not a case worth a longer title.
    public static string AttachTitle(string taskTitle, Guid taskId) => WindowText(taskTitle) + TaskMark(taskId) + TitleSuffix;

    /// <summary>
    /// The title of the window Open Claude opens on a session this PC runs for ANOTHER PC (the "Running for" rows,
    /// TasksWindow.Hosted.cs): <c>For DESKTOP-X: Fix the bar · Claude</c>, made safe for wt's command line as
    /// <see cref="AttachTitle(string)"/> makes a task's.
    /// </summary>
    //
    // Task 153d9ac4: the hosted row passed "For {client}: {title}" to wt raw. A task titled "Hosted sessions missing on
    // both machines; server filter shows pinned" was split by wt at its ';' into two commands: a tab titled "For
    // DESKTOP-EUMPUNP: Hosted sessions missing on both machines" running the default shell, and a second one that tried
    // to launch " server filter shows pinned..." as a program and failed with 0x80070002, "The system cannot find the
    // file specified". The client's name and the title now go through the same cleaning as every other session window,
    // and the window ends with TitleSuffix like them, so the bar draws Claude's icon for it too. The client's own task id
    // is not known here (the row is read-only and keyed by the client), so the window is found again by this exact title.
    public static string HostedAttachTitle(string client, string taskTitle) => AttachTitle($"For {client}: {taskTitle}");

    /// <summary>
    /// Whether a window title is one <see cref="AttachTitle(string, Guid)"/> gave a window on this task, whatever the
    /// task's title was then.
    /// </summary>
    public static bool NamesTask(string? windowTitle, Guid taskId) =>
        windowTitle is not null && windowTitle.EndsWith(TaskMark(taskId) + TitleSuffix, StringComparison.Ordinal);

    // " · 8d3cb8a2": the separator TitleSuffix uses, then the first eight characters of the task's id.
    static string TaskMark(Guid taskId) => $" · {taskId.ToString()[..8]}";

    // The task's title as a window shows it, the rules above: first line, ';' as ',', no leading dashes or spaces, cut to
    // 80 characters. Shared by AttachTitle and SessionName, so the window reads the same whoever titles it.
    static string WindowText(string taskTitle)
    {
        var firstLine = taskTitle.Split('\n')[0].Replace('\r', ' ');
        var clean = firstLine.Replace(';', ',').TrimStart('-', ' ', '\t').Trim();
        var cut = clean.Length > MaxTitle && char.IsHighSurrogate(clean[MaxTitle - 1]) ? MaxTitle - 1 : MaxTitle;
        return clean.Length > MaxTitle ? clean[..cut] : clean;
    }

    /// <summary>What every <see cref="AttachTitle"/> ends with, and so what tells a session's window from other terminals.</summary>
    public const string TitleSuffix = " · Claude";

    // Windows Terminal draws every one of its windows from this one process (no extension, as WindowInfo.ProcessName has it).
    const string TerminalProcess = "WindowsTerminal";

    /// <summary>
    /// Whether a window is one Deskbar opened on a Claude session: a Windows Terminal window titled by
    /// <see cref="AttachTitle"/>. The bar draws Claude's icon for it instead of the terminal's (task 0bd79d0e).
    /// </summary>
    //
    // The TITLE, because it is all there is: Windows Terminal hosts every window in one process, so the process and its
    // command line are the same for a Claude window and a PowerShell one, and the window's own icon is the terminal's
    // logo whatever profile its tab runs (measured: WM_GETICON's ICON_BIG on a "Deskbar Claude" window is the class
    // icon, Windows Terminal's own). The "Deskbar Claude" profile's suppressApplicationTitle keeps the title fixed, and a
    // second tab opened in the window takes the title with it, which is right: the window then shows that tab, not Claude.
    //
    // The process is matched by its exe's file name, so a path from any install location (Store, unpackaged, Preview's
    // WindowsTerminal.exe too) qualifies, and a stray "· Claude" title on any other app does not.
    public static bool IsSessionWindow(string? processPath, string? title) =>
        title is not null
        && title.EndsWith(TitleSuffix, StringComparison.Ordinal)
        && processPath is not null
        && Path.GetFileNameWithoutExtension(processPath).Equals(TerminalProcess, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Where the Claude Code CLI's own exe is, for its icon: the first <c>claude.exe</c> on the PATH, else the native
    /// installer's <c>%USERPROFILE%\.local\bin\claude.exe</c>; None when neither exists.
    /// </summary>
    //
    // An exe only, because the icon is read from it: an npm install puts a claude.cmd on the PATH, which runs node and
    // carries no icon, so it is passed over (and with nothing else the bar keeps the terminal's icon). The installer's
    // folder is the fallback because Deskbar's own PATH is the one it started with, which can predate the install.
    // <paramref name="exists"/> answers whether a file exists, so the rule is a test without a disk.
    public static Maybe<string> ExecutableIn(string? pathVariable, string home, Func<string, bool> exists) =>
        (pathVariable ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.Trim('"'))
            .Where(folder => folder.Length > 0)
            .Append(Path.Combine(home, ".local", "bin"))
            .Select(folder => Path.Combine(folder, "claude.exe"))
            .TryFirst(exists);

    /// <summary>
    /// The folders a workspace's VS Code windows show, as full paths (spec, "Choosing the folder": the editor windows'
    /// folders, "resolved to full paths through those session folders"). A VS Code title names only the folder
    /// (EditorFolder.Of), so each name is matched, ignoring case, against the last segment of the repo of every session
    /// the board knows; a name no repo ends in is left out, since a session cannot be started in a bare name. Each repo
    /// comes once, the most recently joined session's spelling first.
    /// </summary>
    public static IReadOnlyList<string> EditorRepos(IEnumerable<string> folderNames, TaskBoard board)
    {
        var repos = board.Tasks.SelectMany(t => t.Sessions)
            .Where(s => s.Folder != "")
            .OrderByDescending(s => s.Joined)
            .Select(s => Bare(RepoOf(s.Folder)))
            .DistinctBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return folderNames
            .SelectMany(name => repos.Where(repo => LastSegment(repo).Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).Take(1))
            .DistinctBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The command line CreateProcess is given for a console launch: the program quoted, then each argument, quoted only
    /// when it holds a space, a tab or a quote, by the C runtime's rules (a quote as \", and the backslashes before a quote
    /// or the closing quote doubled), which is how claude.exe splits it again.
    /// </summary>
    public static string CommandLine(ConsoleLaunch launch) =>
        string.Join(" ", new[] { $"\"{launch.Program}\"" }.Concat(launch.Arguments.Select(QuoteArgument)));

    static string QuoteArgument(string argument) =>
        argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"')
            ? argument
            : "\"" + Regex.Replace(Regex.Replace(argument, @"(\\*)""", @"$1$1\"""), @"(\\+)$", "$1$1") + "\"";

    static string LastSegment(string folder) => folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";

    // A folder without its trailing separators, except a drive's root (see AttachWindow).
    static string Bare(string folder) =>
        folder.TrimEnd('\\', '/') is var trimmed && trimmed.Length == 2 && trimmed[1] == ':' && folder.Length > 2 ? folder[..3] : trimmed;
}
