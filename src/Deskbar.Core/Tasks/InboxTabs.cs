using CSharpFunctionalExtensions;
using Deskbar.Core.Goals;

namespace Deskbar.Core.Tasks;

// THE TASKS PANEL'S INBOX VIEW, ITS THREE TABS, pure (Deskbar task 740a2231; the design is the workspace's
// notes\tasks-inbox-design.md, section 4). The Inbox is a fourth view of the panel beside List, Matrix and Stats. It
// shows exactly the lines the List shows, under three buttons instead of one long list:
//
//   Needs you   the questions (waiting on you), the tasks handed back because their session went quiet, the tasks
//               that only wait for his merge, those that only wait for his deploy, then the Done tasks (full discs before rings, as the List's pinned block
//               orders them);
//   Claude      the List's Claude working block: starting, working now and waiting for a slot under the cap on running
//               sessions first (task 03b603f9, see InboxSection), then his replies, the ones waiting for a pull
//               request's merge, idle, then the ones the busy machine holds back, then the ones stopped on the usage
//               limit;
//   Notes       the List's four quadrants, captioned in plain words (Do first, Plan, Quick ones, Someday).
//
// THE INPUT IS THE LIST'S OWN GROUPS, after every filter and after the Subtasks checkbox has folded what it folds
// (TasksBoard.View's `listed`), so the three tabs together hold every line the List draws, each once, by construction.
// Nothing here decides what is shown; it only decides under which button a line is shown.
//
// A LINE MOVES WITH ITS BLOCK. The List draws a subtask right under its parent (TaskViews.UnderParents, `nested`), so a
// parent and the subtasks drawn under it are one block, placed by the parent. A subtask never leaves its parent for
// another tab: it would lose the parent it is drawn under. Its own mark still says what state it is in.
//
// TWO FACTS THE LIST DOES NOT GROUP BY are read here:
//   * handed back (TaskItem.HandedBack, StalledTasks): the task stays In progress, so the List draws it in the Claude
//     working block while a session is live on it, else in its quadrant. The Inbox puts it under "Went quiet";
//   * stopped on the usage limit: no field holds it. The app's session poll writes it as the task's status line
//     (ClaudeSessions.NoteLimits) and takes it back once the limit has reset; the caller passes that test in.
//
// While the search box has text, a search by id found a task, or the status filter is Closed, Snoozed, Waiting on others
// or Open and closed (Deskbar task 43592bc5), the tabs do not
// apply (TabsApply): the Inbox lists the matches in the List's order, in one list.
//
// A FOURTH TAB, ALL (the owner: "let's add all tasks here as well"), holds every line the other three hold, each once. It
// is not a place a line is sorted into: a line's own Tab is always one of the three, and All is only a way of looking at
// them together (InboxView.Count and In answer for it from the three). Its order is the one the lines already have:
// since task 03b603f9 the starting, working and slot-waiting lines first (see InboxSection), then Needs you's lines, then
// the rest of Claude's, then Notes', each in its own tab's order under its own captions: Split sorts
// the lines by section, and the sections are declared tab by tab (but for those three), so that order costs nothing and the captions still say
// which part a line is in. The List's order (WaitingOnYou, Claude working, the quadrants, Done last) was the other
// candidate; it was not taken because it would part a tab's sections (Finished would go to the end, away from the
// questions) and the captions would no longer match any tab's. All is declared last: its card is the row's last.
//
// PINNED (task be98c892, "add pinned tasks, which will always show at the top of the inbox"). A task Petre pinned
// (TaskItem.PinnedOnTop) is drawn in a Pinned section above the other sections, and on EVERY tab, All included: "always at
// the top" is read as "whatever tab is on show", since a pin that showed only on its own tab would be gone as soon as he
// looked at another. Its line keeps its own Tab (the one its state gives it), so the tab counts still say how many lines
// each tab holds of its own and a pinned question still counts under Needs you; only In and TabToShow see the pinned
// line in every tab. Its mark still says its state, so a pinned task that asks shows the "?" bubble at the top. Its
// block (its subtasks drawn under it) comes with it, as a block always does; a subtask drawn under its parent follows the
// parent, pinned or not, so its own pin only shows while it has a line of its own. A pinned parent's block holds EVERY
// subtask the List lists, in whatever block its state would put it (task c3cceeb0, TaskViews.NestsUnder): one Claude is
// working on comes up from the Claude tab to sit under it, and still counts in the Claude tab (Split's ownKinds), as every
// line in the Pinned section counts in the tab its own state gives it. The pin needs the tabs: a search, a
// search by id, Closed or Snoozed list the matches as before. The filters no longer hide a pin (Deskbar task 5fb35a17,
// Petre: "pinned tasks should never hide out of the top"): while the tabs apply, the panel lists every open pinned task
// past the assignee, status, goal, Claude and merge filters, snoozed ones too (Deskbar task 074a1efc; not the workspace
// switch, which picks the place to look at, Deskbar task 314d905f, KeepsPin; not a machine chip, which asks where work runs; not a person chip, which asks who a task is with, Deskbar task 8de0db06; not a snoozed task with others, Deskbar task a5dbeef0, KeepsPinAsleep) (TasksBoard.View's
// KeptPinned, TaskViews.Grouped's keep), so the Inbox still only places what the List lists, and the List now lists them.
//
// A FIFTH TAB, RECENT (Deskbar task 21476d41, Petre: "let's have a recent tab where i see things i added recently, i often
// want to open the task i just added and i want to see them easily"), is another way of looking, like All: the lines of
// the tasks he added in the last week, newest first, whichever tab each one's state puts it in (InboxRecent has the
// rules). Its lines are copies kept apart in InboxView.Recent, so a line's own Tab is still one of the first three, and
// All and the other counts are untouched. Since task acca670c it is one list by his last TOUCH (added, his comment, his
// last open of the task's page), latest first; task 2a38121c's running-and-questions tiers are gone. The Pinned section
// does not come with it: the tab's top is what he touched last, and a pin above it would take that place. Declared last, so it is the row's
// last card and no other tab's place on the row (or in the Left / Right keys' walk) changes.
public enum InboxTab { NeedsYou, Claude, Notes, All, Recent }

/// <summary>A filter that hides tasks, as a chip under the Inbox's header while the Filter sheet is folded (task e11a8854).</summary>
// Host (task 5602b339): only the tasks running on one paired server, from a click on its machine chip (HostFilter).
// Person (Deskbar task 8de0db06): only the tasks one other person is on, from a click on their chip (PersonFilter).
public enum InboxFilter { Status, Claude, Workspace, Assignee, Goal, WaitingForMerge, Host, Person }

/// <summary>
/// The captioned part of a tab a line sits in, in the order the parts are drawn. <see cref="Matches"/> is the one list
/// shown while the tabs do not apply.
/// </summary>
// Permissions (Allow / Deny from a task's page) comes first: a permission question holds Claude mid-step, so it is the
// most urgent thing the Inbox can show.
// Merges (task fc4c01dd, Petre with a screenshot of Needs you: "merged should be separate from questions"): a question that
// only asks him to merge a pull request (InboxMark.ReadyToMerge, AskedPullRequests.AsksMerge) leaves Questions for a "To
// merge" section of its own. Its line already wore the merge glyph, yet it sat among the "?" bubbles, while the bar's kind
// buttons have counted "to merge" apart from "questions" since task a0dabf4c; the panel now draws what the bar counts.
// It sits below Went quiet and above To deploy, the bar's own order (BarKind: questions, to merge, to deploy, finished)
// and the order a change goes through: an answer unblocks a session, a merge comes next, then the deploy. It stays in
// Needs you, since only he merges it.
// Deploys (task 1f6ae26e): a task that only waits for his deploy (InboxMark.WaitsForDeploy, DeployWait) sits below the
// questions and the quiet sessions, above Finished. Petre, on such a line among the questions: "this chip shouldn't ask
// for my attention, or should it? if it shouldn't, let it sit below those that are asking for my attention". It is still
// his step, so it stays in Needs you, but it holds up no session: the change is merged, the session has nothing left to
// do until the deploy, and the deploy has no deadline the way a question has. A question ("A or B?") or a quiet session
// stops work until he answers, so those come first. Sections are compared by declaration order (Split's OrderBy), and
// none is stored or traced as a number (the Inbox's signature writes names), so adding one in the middle is safe.
// Pinned (task be98c892) is first, above the permission questions: the user put it there, and a pinned task that asks
// for permission is still at the top. Declared first, so Split's OrderBy puts it on top in every tab.
// WaitingForSlot (task f9b7a6cc, "i have a limit of 10 parallel sessions in deskbar but there are 14 items in claude"): a
// task whose resume or start ClaudeSessions holds back because the cap on running sessions (AppState.ClaudeMaxSessions)
// is reached. Its session has no process and runs nothing, yet it used to sit among the working and idle lines, so the
// Claude tab looked as if more sessions ran than the cap allows. It sits below Idle and above the usage limit: it runs by
// itself as soon as a slot frees, while a limit stop waits for the reset.
// Replied (task 1500626c, "when the last message is mine, remove from questions"): a question Petre has answered, his
// reply the last word since it was asked (RepliedTasks.LastWordIsYours). It is Claude's turn, so it leaves Needs you for
// the top of the Claude tab, where the line he just dealt with is easy to find again. Its status stays Waiting on you
// until the session settles the question (Ruling 49); a new ask or the session's comment brings it back to Questions.
// WaitingForMerge: a task whose own pull request is open and waits for someone else's merge, nothing asked of the user and
// Claude not at work on it (InboxMark.WaitsForMerge). In a company most pull requests wait on a reviewer, not on the person
// who started the task, and such a task used to read "Claude is idle" among the idle lines, or sat in its quadrant once its
// session had ended, so the tasks waiting on a merge were nowhere together. It is Claude's work, so it sits in the Claude
// tab, below Working now (those still move) and above Idle (those have nothing pending anywhere). Placed by the mark
// (ForMerge), as Deploys is, so the section never disagrees with the line's glyph. A session's ask that only waits for a
// merge the user cannot make (task 4d890f8c, AskedPullRequests.WaitsOnOthersMerge) is taken back or never raised, so its
// task lands here rather than under Questions; MarkOf needs no rule of its own for it.
// NotStarted (task 72358c2f, Petre: "when claude creates subtasks, they shouldn't be notes; notes are for me only"): a task
// assigned to Claude that no session has taken up yet (NotStarted below): a session's `task later`, `task add --session`
// or `task subtask --no-start`, or a note he assigned to Claude himself. With no session the List draws it in its
// quadrant, so it used to sit in the Notes tab with the note's mark, among the notes he wrote himself. It is Claude's
// work, so it sits in the Claude tab, last: nothing runs on it, and nothing starts it by itself (a session is offered it
// when one starts on its workspace, TaskBoard.Offered, or he presses Start Claude on this).
// MachineBusy (task 635f96d2, Petre: "held tasks should be differentiated for why they're being hold - ai limit vs computer
// resources"): a task the machine-busy hold keeps back (MachineLoadReport.WaitsForMachine, InboxMark.MachineBusy): a
// session paused mid-turn until the machine calms down, one told to carry on that has not started yet, one waiting for
// memory to rerun a command, and a start or resume queued with "machine busy". Before, a paused session sat under Idle
// (its line read like a finished turn) and a queued start under Waiting for a slot (the cap's words), so nothing said the
// PC was the reason. It sits beside the usage limit, the other hold, and above it: it carries on by itself as soon as the
// load drops, while the limit waits for a reset. Placed by the mark (ForMachine), so the section never disagrees with the
// line's chip.
// HeldByYou (task 5e98db4d, report #81): a task Petre held by hand with a plain hold (InboxMark.HeldByYou). It used to
// sit under Idle or Not started, mixed with tasks that could be picked up at any moment, so eleven held tasks were hard to
// find. It sits after the usage limit: the waits above it all clear by themselves, and this one only clears when he says
// so (Start anyway, or a comment). Placed by the mark (ForHeld), as Machine busy is, so the section never disagrees with
// the line's hand.
// AddedToday, AddedYesterday, AddedEarlier (Deskbar task 21476d41): the Recent tab's three parts, by the local day the
// task was added (InboxRecent); since task 2a38121c by the day of its latest activity, under Working now and Questions,
// which the tab borrows (the names stay, so no stored or traced number changes). They hold only the Recent tab's copies, never a line of the other tabs, so where they sit
// in the order matters only among themselves: after Someday, before Matches, which stays last.
// WORKING AND PENDING ON TOP (Deskbar task 03b603f9, Petre: "put working and pending at the top, not bottom in the inbox,
// so when i add a task, it's at the top of the list immediately, and in recents too"). Starting (a start in flight, see
// ForStarting), WorkingNow and WaitingForSlot are declared right after Pinned, so Split's OrderBy puts them above every
// other section in every tab that holds them: on top of the Claude tab, and on top of All, above even the questions. They
// are what moves right now or is about to, the same tasks the bar's "running · pending" chip lists first (ClaudeRuns), and a
// task he has just added with Claude started is the newest of them, so he finds it at the top instead of under the Needs
// you part and below every idle and held line, where "Not started" (its section until its session showed up) used to put
// it. Needs you keeps its own order: none of the three is in it. The holds that wait for a reset or for him (Machine busy,
// Usage limit, Held by you) stay low: the chip calls a limit stop pending too, but it can last hours, and a hundred of them
// on top would bury the questions. Replied, which used to head the Claude tab, now comes right after these three.
// FixesRedMain (Deskbar task ac76f81c, RedMainFixes): a merge question from the task that owns a red main's fix
// (RedMain.Owner). Every other task on that repository was told to wait for it, so it is the merge that unblocks the rest,
// and it used to wait in "To merge" among the others (a one-line fix sat 2h20m on 2026-12-14). Declared right above
// Merges: the top of the merges, still below the questions and the quiet sessions, which stop a session each. Placed by
// the mark (ForMergeAsk), so the line still wears the merge glyph; its words say how many tasks wait.
// WithOthers (Deskbar task f196b3b9, Petre: "give tasks that have been initiated from github a distinct look, not a question,
// so that i know to prioritize them; they're from real people waiting on me; also, pin them and put them at the top", then "not
// only initiated by others, but where there are other people or their deskbars involved"): a pinned task other people are involved in (TaskItem.WithOthers) is drawn in a "With others" section of its own, declared
// before Pinned so it is the very top of every tab: a colleague waits on it, which outranks the user's own pins. It is a
// pinned section in every other way (IsPinned below): held by every tab, its lines counted in the tab their own state
// gives them, kept out of the workspace groups. The first thread with someone at its other end pins the task (TaskBoard.AddIssue); once the user
// unpins it, it goes back to the section its state gives it and keeps only its look (the line's ring and mark).
// WAITING ON OTHERS, ABOVE SNOOZED IN ALL (Deskbar task 99d102ec, Deskbar-reports #137; the owner's pick B of the mockup
// docs/superpowers/mockups/2026-12-18-waiting-on-others.html, "out of view, like a snooze"). A task whose own side is
// finished while a colleague has the next move on a thread (TaskStatus.WaitingOnOthers) is out of view (IsOutOfView): the
// panel hands Split those tasks in a WaitingOnOthers group right before the Snoozed one (TasksBoard.View, only while the
// tabs apply under Open), and their lines go to a WaitingOnOthers section declared just above Snoozed, whose tab is All
// alone, as Snoozed's is. Needs you, Claude and Notes neither show nor count them; the line wears the hourglass
// (InboxMark.WaitsOnOthers). It leaves the section when the other side answers (In progress) or the thread closes (Done).
// A pinned one is not kept on top (KeepsPinAsleep), and none is a Recent line (InboxRecent).
// SNOOZED, AT THE BOTTOM OF ALL (Deskbar task 6dd66a82, Petre: "let All filter include snoozed as well; at the bottom, in
// a separate section, called snoozed"). Under the Open status the panel hands Split the snoozed tasks too, in a Snoozed
// group after every other (TasksBoard.View, only while the tabs apply), and their lines go to a Snoozed section declared
// after Someday, so the sort by section leaves it the last of All. Its lines' own Tab is All (TabOf), the one exception to
// "a line's own tab is one of the three": they belong to no other tab, so Needs you, Claude and Notes neither show nor
// count them. All shows them but no longer counts them (Deskbar task a371fff4, Petre on the cards: "don't include snoozed
// tasks or projects ... also don't include in all"): a snoozed line is Asleep (InboxLine.Asleep), and no card counts an
// asleep line. A snoozed PINNED task is not among them: it stays in the Pinned section on
// top (Deskbar task 074a1efc, TasksBoard's KeptPinned), with All for its tab. A snoozed pinned task WITH OTHERS is among
// them (Deskbar task a5dbeef0, KeepsPinAsleep): it waits on them, so it is out of view in its workspace's Snoozed section. A snoozed task is never a Recent line
// (InboxRecent). Grouped by workspace, each workspace ends with its own Snoozed section (Petre: "at the bottom of each
// workspace, not at the bottom of the inbox"): InboxWorkspaceGroups.Arrange keeps Split's section order inside a
// workspace, so being declared last is enough. Ungrouped, it is the bottom of All.
// STUCK (Deskbar task d696b5fd, Petre: "stuck sessions should get priority, get into my priority section, pinned section
// ... sessions that claude has questions for should be where they are. i want only permission requests to bubble up", then
// pick A of "how should the Inbox and the bar alert you"): a task whose session has stopped mid-step on a permission or a
// dialog only a click of his clears (IsStuck: the Allow / Deny card, a dialog read off the session's screen, a permission or
// MCP dialog placed from Claude Code's Notification hook, the MCP servers question that holds a start). Drawn above every
// other section, With others and Pinned included, and on every tab, as a pinned line is (IsPinned): nothing else the Inbox
// shows has stopped a session that was in the middle of its work. Its line counts in the tab its state gives it (Needs you),
// as a pinned line does. A question Claude asks with `task ask` is not stuck: it stays in Questions, where it was.
// The Permissions section stays for that tab bookkeeping (a permission card's own section, so its own tab), but a tabbed
// line never shows under it now: Split draws it under Stuck.
public enum InboxSection { Stuck, WithOthers, Pinned, Starting, WorkingNow, WaitingForSlot, Permissions, Questions, WentQuiet, FixesRedMain, Merges, Deploys, Finished, Replied, WaitingForMerge, Idle, MachineBusy, UsageLimit, HeldByYou, NotStarted, DoFirst, Plan, QuickOnes, Someday, WaitingOnOthers, Snoozed, AddedToday, AddedYesterday, AddedEarlier, Matches }

/// <summary>
/// A line's state mark: one shape per state, so the marks are told apart without their colours (spec, "A line").
/// </summary>
// ReadyToMerge (task b99e5596): the question only asks for a pull request's merge (AskedPullRequests.AsksMerge), so it gets
// a merge glyph instead of the "?" bubble. Added last, so no stored or traced number of the others changes.
// DeployUnchecked (task 485ba96b): finished and merged, and its session cannot tell whether it was deployed
// (TaskItem.DeployUnknown), so a mark of its own instead of "finished, not running yet", and never the "?" bubble.
// WaitsForMerge: in progress, nothing asked, Claude not at work, and one of the task's own pull requests is known to be
// open (HasOpenPullRequest, from what Deskbar's GitHub watch last heard). Not "Waits for your merge" (ReadyToMerge): that
// one is a question to the user; this one waits on whoever merges, so it is not amber. Added last, as ReadyToMerge was.
// NotStarted (task 72358c2f): Claude's, and no session has taken it up yet (InboxTabs.NotStarted). Not the note's mark,
// which is for the notes Petre writes himself. Added last, as WaitsForMerge was.
// MachineBusy (task 635f96d2): the machine-busy hold keeps it back (MarkOf's waitsForMachine), not the usage. Its own chip
// mark, so the two holds are told apart on the line as on the Claude card. Added last, as NotStarted was.
// WaitsForSlot (task 0a64f87a, Petre: "shouldn't i be seeing queued tasks here?", the owner's pick A of the "queued tasks
// on the Claude card" mockup): its start or resume waits for a free slot under the cap on running sessions (MarkOf's
// waitsForSlot), the third reason a Claude task does not run yet, beside the usage limit and the busy machine. Before,
// such a line wore the not-started ring or the pause sign, and the Claude card counted it nowhere, so 26 queued tasks
// showed on no card. Its own queue mark, so the card can count it as it counts the two holds. Added last, as MachineBusy was.
// WaitsOnOthers (Deskbar-reports #137): the task's own side is finished and a colleague has the next move on a thread
// (TaskStatus.WaitingOnOthers). An hourglass, never amber: nothing waits on the user. Added last, as MergedNotRunning was.
// HeldByYou (task 5e98db4d, report #81, the owner's pick A of the "held by you" mockup): Petre held the task by hand with a
// plain hold (`task hold`, the line menu's Hold; ReserveStop.IsHeld), so nothing runs on it until he presses Start anyway
// or comments. Before, such a line wore the idle pause sign or the not-started ring and the Claude card counted it nowhere:
// eleven held tasks showed on no card. A hold until the limits are back (ReserveStop.LimitsHeldLine) is not this mark: it
// is a wait for the usage and keeps UsageLimit. Its own raised-hand mark, so the card can count it beside the three
// waits. Added last, as WaitsForSlot was.
public enum InboxMark { Asks, WentQuiet, Finished, FinishedNotRunning, Working, Idle, UsageLimit, Note, Closed, Snoozed, AsksPermission, WaitsForDeploy, ReadyToMerge, DeployUnchecked, WaitsForMerge, NotStarted, MachineBusy, WaitsForSlot, HeldByYou, MergedNotRunning, WaitsOnOthers }

/// <summary>
/// One line of the Inbox: the task, its tab and section, its mark, when its state began (the time the line shows), whether
/// it is drawn under its parent, and whether it has a related or duplicate link (a small mark).
/// </summary>
public sealed record InboxLine(Guid Id, InboxTab Tab, InboxSection Section, InboxMark Mark, DateTimeOffset Since, bool Nested, bool Linked)
{
    /// <summary>
    /// The workspace block the line is drawn in while the Inbox groups by workspace (InboxWorkspaceGroups, tasks 5fbb78ea
    /// and f99d70e7): its block's workspace, none for a free task. Null while the lines are not grouped (one workspace on
    /// show, a search), and on a pinned line, which stays above every workspace.
    /// </summary>
    public Maybe<Guid>? Group { get; init; }

    /// <summary>
    /// Whether the line is put away, so no tab's card counts it (Deskbar task a371fff4): its task is snoozed (a Snoozed
    /// section line, or a snoozed pinned line kept on top), or its task's project is asleep (ProjectSnoozes), which the
    /// panel sets with <see cref="InboxView.WithAsleep"/>. The line is still drawn where it was; only the counts leave it out.
    /// </summary>
    // WHY THE COUNTS SKIP THEM (Deskbar task a371fff4, Petre, with a screenshot of the Needs you card at 94: "don't include
    // snoozed tasks or projects", then "also don't include in all"). A snooze, his own or his project's weekend one, says
    // "not now", so a number that tells him how much waits on him must not grow with what he put away. A project's sleep
    // leaves some of its tasks awake (one woken by hand, a recurring one, one added after the sleep began: InboxProjects'
    // SNOOZED AT THE BOTTOM), and their block is drawn last under the sleeping project's line; those are the project's too,
    // so they are not counted either. A flag on the line rather than a filter in the panel, so every count that asks
    // InboxView (the cards, their "of N" totals, the Claude card's held and working numbers) skips the same lines.
    public bool Asleep { get; init; }
}

/// <summary>
/// The Inbox as drawn: whether the tabs apply, and every line in the order it is drawn (by tab, then section, then the
/// List's order; with no tabs, the List's order alone).
/// </summary>
public sealed record InboxView(bool Tabbed, IReadOnlyList<InboxLine> Lines)
{
    public static readonly InboxView Empty = new(true, []);

    /// <summary>
    /// The Recent tab's lines in the order they are drawn, newest first (Deskbar task 21476d41, InboxRecent.With): copies
    /// of lines in <see cref="Lines"/>, with the Recent tab, a day section, no workspace run and no nesting. Kept apart
    /// from <see cref="Lines"/> so that nothing counting or sorting those (All's count, the sort, the workspace runs, the
    /// held counts) sees a line twice. Empty while the tabs do not apply.
    /// </summary>
    public IReadOnlyList<InboxLine> Recent { get; init; } = [];

    /// <summary>
    /// A tab's count on its button: the lines whose own tab it is. All counts every line, each once. A pinned line is
    /// shown in every tab (<see cref="In"/>) but counted only in its own, so a pinned note does not make Needs you say 1.
    /// An asleep line (<see cref="InboxLine.Asleep"/>: snoozed, or in a sleeping project) counts in no tab, All included.
    /// </summary>
    public int Count(InboxTab tab) =>
        tab == InboxTab.Recent ? Recent.Count(Counts) : Lines.Count(l => Counts(l) && (tab == InboxTab.All || l.Tab == tab));

    /// <summary>
    /// Whether a line counts on the cards: any line while the tabs do not apply, else only one not asleep.
    /// </summary>
    // Only while the tabs apply (review finding on Deskbar task a371fff4): under the Snoozed filter, a search or a search
    // by id the cards are dimmed and count the matches, and under Snoozed every match is asleep, so skipping them there
    // made every card read 0 beside a list of snoozed lines.
    public bool Counts(InboxLine line) => !Tabbed || !line.Asleep;

    /// <summary>
    /// How many of a tab's lines carry the working mark (<see cref="InboxMark.Working"/>), the lines whose icon spins: the
    /// number the Claude card shows. Counted the way <see cref="Count"/> counts, by each line's own tab, so it never passes
    /// the tab's count; and over the same lines, after every filter and the workspace scope, so it is what the user sees
    /// spinning. A task with two working sessions is one line and counts once.
    /// </summary>
    public int Working(InboxTab tab) => Marked(tab, InboxMark.Working);

    /// <summary>
    /// How many of a tab's lines carry a mark, counted as <see cref="Working"/> counts (by each line's own tab, All every
    /// line). The Claude card asks it for the two holds (task 635f96d2): <see cref="InboxMark.UsageLimit"/> and
    /// <see cref="InboxMark.MachineBusy"/>, for the queued lines (task 0a64f87a, <see cref="InboxMark.WaitsForSlot"/>) and
    /// for the tasks Petre held by hand (task 5e98db4d, <see cref="InboxMark.HeldByYou"/>).
    /// </summary>
    // An asleep line is skipped here as in Count, so a card's held or working number never passes its own count.
    public int Marked(InboxTab tab, InboxMark mark) =>
        tab == InboxTab.Recent ? Recent.Count(l => Counts(l) && l.Mark == mark)
        : Lines.Count(l => Counts(l) && l.Mark == mark && (tab == InboxTab.All || l.Tab == tab));

    /// <summary>
    /// The view with every line of the tasks <paramref name="asleep"/> names marked <see cref="InboxLine.Asleep"/>, in
    /// <see cref="Lines"/> and <see cref="Recent"/> both, so the counts skip them (Deskbar task a371fff4). The panel hands
    /// it the tasks of the projects asleep now; a snoozed task's line is marked by Split already. Nothing is moved or dropped.
    /// </summary>
    public InboxView WithAsleep(IReadOnlySet<Guid> asleep) =>
        asleep.Count == 0 ? this
        : this with
        {
            Lines = Lines.Select(l => asleep.Contains(l.Id) ? l with { Asleep = true } : l).ToArray(),
            Recent = Recent.Select(l => asleep.Contains(l.Id) ? l with { Asleep = true } : l).ToArray(),
        };

    /// <summary>
    /// A tab's lines, in the order they are drawn. All's are every line in the order Split left them: by tab, then by
    /// section, then the List's order (see the header).
    /// </summary>
    public IReadOnlyList<InboxLine> In(InboxTab tab) => tab == InboxTab.Recent ? Recent : Lines.Where(l => Holds(tab, l)).ToArray();

    /// <summary>The tab that holds a task's line, none when the Inbox has no line for it. A line's own tab: All only for a snoozed line, which no other tab holds (Deskbar task 6dd66a82).</summary>
    public Maybe<InboxTab> TabOf(Guid id) => Lines.TryFirst(l => l.Id == id).Map(l => l.Tab);

    /// <summary>
    /// The tab to show a task's line in, from the tab on show: the tab on show while it holds the line (All holds every
    /// line, so a user looking at All stays there), else the line's own tab; none when the Inbox has no line for it.
    /// Every "bring this task's line on show" asks this (a task shown from the bar, a task just added, a terminal in front),
    /// so none of them takes the user out of All to a tab that holds less.
    /// </summary>
    public Maybe<InboxTab> TabToShow(Guid id, InboxTab onShow) =>
        Lines.TryFirst(l => l.Id == id).Map(l => Holds(onShow, l) ? onShow : l.Tab);

    // A pinned line (task be98c892) is held by every tab, on top; any other by its own tab and by All. Recent (task
    // 21476d41) holds the lines it has a copy of, so a task just added and shown while Recent is on show keeps Recent on
    // show, and one added more than a week ago takes the user to its own tab.
    bool Holds(InboxTab tab, InboxLine line) =>
        tab == InboxTab.Recent ? Recent.Any(r => r.Id == line.Id) : tab == InboxTab.All || line.Tab == tab || InboxTabs.IsPinned(line.Section);
}

public static class InboxTabs
{
    /// <summary>The tab a section belongs to.</summary>
    public static InboxTab TabOf(InboxSection section) => section switch
    {
        InboxSection.Permissions or InboxSection.Questions or InboxSection.WentQuiet or InboxSection.FixesRedMain or InboxSection.Merges or InboxSection.Deploys
            or InboxSection.Finished => InboxTab.NeedsYou,
        InboxSection.Starting or InboxSection.Replied or InboxSection.WorkingNow or InboxSection.WaitingForMerge or InboxSection.Idle or InboxSection.WaitingForSlot or InboxSection.MachineBusy or InboxSection.UsageLimit or InboxSection.HeldByYou or InboxSection.NotStarted => InboxTab.Claude,
        InboxSection.AddedToday or InboxSection.AddedYesterday or InboxSection.AddedEarlier => InboxTab.Recent,
        // Only All shows the snoozed tasks (Deskbar task 6dd66a82, see the section's comment).
        // Waiting on others too (Deskbar-reports #137, the owner's pick B: out of view like a snooze).
        InboxSection.WaitingOnOthers or InboxSection.Snoozed => InboxTab.All,
        // A pinned line's own tab comes from the section its state would give it (Split), never from Pinned; Notes only
        // answers for a caller that asks about the section itself.
        _ => InboxTab.Notes,
    };

    /// <summary>
    /// A section's caption and the plain words after it ("Do first", "urgent and important"); "" for no words. The Notes
    /// sections carry Covey's words after the plain caption (spec, "The three tabs").
    /// </summary>
    public static (string Caption, string Words) CaptionOf(InboxSection section) => section switch
    {
        InboxSection.Stuck => ("Stuck", "a session stopped until you click"),
        InboxSection.WithOthers => ("With others", "a person or their Deskbar waits on it"),
        InboxSection.Pinned => ("Pinned", "kept on top"),
        InboxSection.Permissions => ("Asks permission", "a yes or a no"),
        InboxSection.Questions => ("Questions", ""),
        InboxSection.WentQuiet => ("Went quiet", "no update for a while"),
        InboxSection.FixesRedMain => ("Fixes red main", "merge first, other tasks wait on it"),
        InboxSection.Merges => ("To merge", "a pull request waits for you"),
        InboxSection.Deploys => ("To deploy", "merged, not running yet"),
        InboxSection.Finished => ("Finished", "check, then close"),
        InboxSection.Replied => ("Your reply", "Claude's turn"),
        // A start in flight (task 03b603f9): asked for, its session not found yet; it is a "Working now" line moments later.
        InboxSection.Starting => ("Starting", "a session is on its way"),
        InboxSection.WorkingNow => ("Working now", ""),
        InboxSection.WaitingForMerge => ("Waiting for merge", "pull request open, nothing asked"),
        InboxSection.Idle => ("Idle", "finished a turn, asked nothing"),
        InboxSection.WaitingForSlot => ("Waiting for a slot", "starts when one frees"),
        // The PC, not the usage (task 635f96d2): the words say what it waits for and that nothing needs doing.
        InboxSection.MachineBusy => ("Machine busy", "carries on when the load drops"),
        // "Usage limit" rather than "Stopped" (task ff885580): the section now holds every wait for the usage, the reserve
        // stop, a hold until the limits are back and a start the pace keeps back, not only a session the limit stopped.
        InboxSection.UsageLimit => ("Usage limit", "carries on when the usage allows"),
        // Held by hand (task 5e98db4d): the words name the two things that lift a hold, as ReserveStop.HeldLine does.
        InboxSection.HeldByYou => ("Held by you", "Start anyway or a comment carries on"),
        InboxSection.NotStarted => ("Not started", "Claude's, no session yet"),
        InboxSection.DoFirst => ("Do first", "urgent and important"),
        InboxSection.Plan => ("Plan", "important, not urgent"),
        InboxSection.QuickOnes => ("Quick ones", "urgent, not important"),
        InboxSection.Someday => ("Someday", "neither"),
        InboxSection.WaitingOnOthers => ("Waiting on others", "back when they answer"),
        InboxSection.Snoozed => ("Snoozed", "back when the snooze ends"),
        // The Recent tab's days (task 21476d41): by his last touch of the task since task acca670c (it was when the task
        // was added, hence the names), on the local clock. "Today", not "Added today": a task added last month that he
        // opened this morning sits here too.
        InboxSection.AddedToday => ("Today", ""),
        InboxSection.AddedYesterday => ("Yesterday", ""),
        InboxSection.AddedEarlier => ("Earlier", $"the last {InboxRecent.Days} days"),
        _ => ("Matches", ""),
    };

    /// <summary>
    /// Whether the three tabs apply: not while the search box has words, not while a search by id found a task, and not
    /// under the Closed or Snoozed status filter. Then the Inbox lists the matches in one list.
    /// </summary>
    // Nor under Open and closed (Deskbar task 43592bc5): under the tabs a project's tasks are folded behind its line, so the
    // closed ones he asked for would have been out of sight. One flat list, as for a person's chip (task 8de0db06).
    public static bool TabsApply(TaskFilter filter, bool searchBlank, bool foundById) =>
        searchBlank && !foundById && filter is not (TaskFilter.Closed or TaskFilter.Snoozed or TaskFilter.WaitingOnOthers or TaskFilter.OpenAndClosed);

    /// <summary>
    /// The Inbox's lines from the List's groups (see the header).
    /// </summary>
    /// <param name="listed">The groups the List draws, in order, after every filter and fold.</param>
    /// <param name="nested">The subtasks drawn right under their parent (TaskViews.UnderParents).</param>
    /// <param name="board">The board, for the links each line marks.</param>
    /// <param name="stoppedOnLimit">Whether a task waits for the usage limit (InboxMarks.WaitsForLimit in the app, task ff885580).</param>
    /// <param name="busy">Whether a session of the task is working right now; none counts every live one as working, as the List does.</param>
    /// <param name="hollow">Whether a Done task's tick is the hollow ring (its change does not run yet).</param>
    /// <param name="tabbed">Whether the tabs apply (<see cref="TabsApply"/>).</param>
    /// <param name="asksPermission">Whether a session of the task has a permission question on show (PermissionDesk).</param>
    /// <param name="unchecked">Whether the task's delivery is DeliveryStage.Unchecked (task 485ba96b, TaskDelivery.Unchecked).</param>
    /// <param name="waitsForSlot">Whether the task's resume or start waits for a free slot under the cap (task f9b7a6cc).</param>
    /// <param name="ownKinds">The List group each task was in before TaskViews.UnderParents moved it under its parent: a
    /// line in the Pinned section counts in the tab of that group, not its parent's (task c3cceeb0).</param>
    /// <param name="replied">Whether a waiting task's last word is Petre's reply (task 1500626c,
    /// RepliedTasks.LastWordIsYours); none leaves every question among the questions.</param>
    /// <param name="waitsForMerge">Whether one of the task's own pull requests is known to be open (HasOpenPullRequest);
    /// none leaves every such task idle, as before.</param>
    /// <param name="waitsForMachine">Whether the machine-busy hold keeps the task back (task 635f96d2,
    /// MachineLoadReport.WaitsForMachine); none leaves such a task where it was, idle or waiting for a slot.</param>
    /// <param name="rechecking">Whether Claude is at work on a recheck he pressed (task d2ad43c0,
    /// RepliedTasks.RecheckUnderWay): a deploy wait shows the working mark meanwhile. None: never.</param>
    /// <param name="starting">Whether a start of the task is in flight (task 03b603f9, ClaudeTaskActions.Starting in the
    /// app): its line goes under Starting, on top. None: never.</param>
    /// <param name="fixesRedMain">Whether the task owns a red main's fix (task ac76f81c, RedMainFixes.Of): its merge
    /// question goes under Fixes red main, above To merge. None: never.</param>
    public static InboxView Split(IReadOnlyList<TaskGroup> listed, IReadOnlySet<Guid> nested, TaskBoard board,
        Func<TaskItem, bool> stoppedOnLimit, Func<TaskItem, bool>? busy = null, Func<TaskItem, bool>? hollow = null, bool tabbed = true,
        Func<TaskItem, bool>? asksPermission = null, Func<TaskItem, bool>? @unchecked = null, Func<TaskItem, bool>? waitsForSlot = null,
        IReadOnlyDictionary<Guid, TaskGroupKind>? ownKinds = null, Func<TaskItem, bool>? replied = null, Func<TaskItem, bool>? waitsForMerge = null,
        Func<TaskItem, bool>? waitsForMachine = null, Func<TaskItem, bool>? rechecking = null, Func<TaskItem, bool>? starting = null,
        Func<TaskItem, bool>? fixesRedMain = null, Func<TaskItem, bool>? freshStart = null)
    {
        // Each task's subtasks, looked up once per split instead of scanning the whole board per line (Deskbar task
        // 2a1368dd, "deskbar is sluggish": StillAsksUnder and CarriesSubtasks below each walked all 2,441 tasks per line).
        var childrenOf = board.Tasks.Where(c => c.ParentId.HasValue).ToLookup(c => c.ParentId.Value);
        // Which tasks have a link of any kind, worked out once for every line's HasLinks (TaskBoard.LinkedIds has why).
        var linked = board.LinkedIds();
        // A BLOCK LEAVES QUESTIONS ONLY WHEN NOTHING IN IT STILL ASKS (task 1500626c, review finding). A line drawn under
        // its parent goes where its parent's block goes, so a parent he replied to would take a subtask's unanswered
        // question with it out of Needs you. A parent counts as replied only while no subtask drawn under it (at any depth)
        // still waits on him with a question his reply has not answered. The reverse case, a replied subtask under a
        // parent that still asks, stays in Questions with the block, its own mark showing it is Claude's turn there.
        bool StillAsksUnder(TaskItem parent, int depth) =>
            depth < 16 && childrenOf[parent.Id].Any(c => nested.Contains(c.Id)
                && (c is { IsOpen: true, Status: TaskStatus.WaitingOnYou } && !replied!(c) || StillAsksUnder(c, depth + 1)));
        var blockReplied = replied is null ? null : new Func<TaskItem, bool>(t => replied(t) && !StillAsksUnder(t, 0));
        // The tab a line under a pinned parent counts in: the one its own state gives it, from the group it was in before it
        // was moved (a working subtask counts under Claude, though drawn under its pinned parent). Elsewhere a line under
        // its parent counts with the parent's block, as before.
        // The section a line's state gives it: the List's group first, then the moves the mark decides (each ForX below).
        InboxSection Place(TaskGroupKind kind, TaskItem task, InboxMark mark) =>
            ForStarting(ForHeld(ForMachine(ForMerge(ForReply(ForMergeAsk(ForDeploy(SectionOf(kind, task, stoppedOnLimit, asksPermission, waitsForSlot), mark), mark, fixesRedMain?.Invoke(task) == true), mark), mark), mark), mark), task, starting, freshStart);
        InboxTab TabUnder(TaskItem task, InboxSection section, InboxSection own, InboxMark mark) =>
            IsPinned(section) && ownKinds is not null && ownKinds.TryGetValue(task.Id, out var kind)
                ? TabOf(Place(kind, task, mark))
                : TabOf(own);
        // Whether a block's first line has subtasks drawn under it (TaskViews.UnderParents): a pinned parent takes every one
        // of them, asking ones included, so it keeps its pinned place (TopOf).
        bool CarriesSubtasks(TaskItem parent) => childrenOf[parent.Id].Any(c => nested.Contains(c.Id));
        var lines = new List<InboxLine>();
        foreach (var group in listed)
        {
            // `section` is where the block is drawn, `own` the section its state gives it, whose tab is the line's own: the
            // two differ only for a pinned block (task be98c892), drawn under Pinned and counted in its own tab.
            var section = InboxSection.Matches;
            var own = InboxSection.Matches;
            foreach (var task in group.Tasks)
            {
                // A line drawn under its parent goes where its parent went; a parent (or a line with no parent above it in
                // this group, which only a hand-edited file could make) is placed by its own state.
                var under = nested.Contains(task.Id) && lines.Count > 0 && section != InboxSection.Matches;
                var mark = MarkOf(task, stoppedOnLimit, busy, hollow, asksPermission, @unchecked, blockReplied, waitsForMerge, waitsForMachine, waitsForSlot, rechecking);
                if (!under)
                {
                    own = Place(group.Kind, task, mark);
                    section = TopOf(task, own, mark, CarriesSubtasks(task));
                }
                // A snoozed task on show in the Pinned section (Deskbar task 074a1efc, TasksBoard.View's KeptPinned) is
                // put away, so it counts in no tab but All: a snoozed pinned question must not make Needs you say 1.
                var tab = IsPinned(section) && task.IsSnoozed ? InboxTab.All : under ? TabUnder(task, section, own, mark) : TabOf(own);
                // A snoozed task's line is put away (Deskbar task a371fff4): drawn as before, counted by no card.
                lines.Add(new InboxLine(task.Id, tab, section, mark, SinceOf(task, mark), nested.Contains(task.Id),
                    linked.Contains(task.Id)) { Asleep = task.IsSnoozed });
            }
        }
        // OrderBy is stable, so inside a section the List's order stands.
        return tabbed
            ? new InboxView(true, lines.OrderBy(l => l.Section).ToArray())
            : new InboxView(false, lines.Select(l => l with { Section = InboxSection.Matches }).ToArray());
    }

    // Where a block goes, by its first line and the List's group it is in (see the header).
    // A permission question puts its task first in Needs you, whatever its group (an open task: a closed or snoozed one
    // stays among the matches).
    // A task waiting for a slot under the cap (task f9b7a6cc) goes to its own Claude section from whichever group the List
    // drew it in: a held resume's task is in the Claude working block (its session has not ended, it only does not run),
    // a held start's task has no session yet and sits in its quadrant. Both are Claude's work that runs once a slot frees.
    static InboxSection SectionOf(TaskGroupKind kind, TaskItem task, Func<TaskItem, bool> stoppedOnLimit, Func<TaskItem, bool>? asksPermission,
        Func<TaskItem, bool>? waitsForSlot) =>
        kind switch
        {
            not (TaskGroupKind.Closed or TaskGroupKind.Snoozed or TaskGroupKind.WaitingOnOthers) when asksPermission?.Invoke(task) == true => InboxSection.Permissions,
            TaskGroupKind.WaitingOnYou => task.Status == TaskStatus.Done ? InboxSection.Finished : InboxSection.Questions,
            // A Snoozed group under the tabs is All's bottom section (Deskbar task 6dd66a82); with no tabs every line is a
            // match anyway (Split), so the Snoozed filter's list is as before.
            TaskGroupKind.Snoozed => InboxSection.Snoozed,
            // All's section above Snoozed (Deskbar-reports #137): out of view like a snooze, back when the other side answers.
            TaskGroupKind.WaitingOnOthers => InboxSection.WaitingOnOthers,
            TaskGroupKind.Closed => InboxSection.Matches,
            _ when HandedBack(task) => InboxSection.WentQuiet,
            _ when stoppedOnLimit(task) => InboxSection.UsageLimit,
            _ when waitsForSlot?.Invoke(task) == true => InboxSection.WaitingForSlot,
            // From its quadrant only: a task with no session is drawn nowhere else (see the section's comment).
            TaskGroupKind.I or TaskGroupKind.II or TaskGroupKind.III or TaskGroupKind.IV when NotStarted(task) => InboxSection.NotStarted,
            TaskGroupKind.ClaudeWorking => InboxSection.WorkingNow,
            TaskGroupKind.ClaudeIdle => InboxSection.Idle,
            TaskGroupKind.I => InboxSection.DoFirst,
            TaskGroupKind.II => InboxSection.Plan,
            TaskGroupKind.III => InboxSection.QuickOnes,
            _ => InboxSection.Someday,
        };

    // Pinned to the top (task be98c892): a pinned task's block goes to the Pinned section, unless it is among the matches
    // (a closed or snoozed task under its own filter), where no section applies, or in All's Snoozed section (Deskbar task
    // 6dd66a82). A snoozed pinned task reaches that section only with others (Deskbar task a5dbeef0, KeepsPinAsleep), and
// there it stays: Snoozed is its section. Any other snoozed pinned task never reaches it: the panel keeps it in its open group (TasksBoard's
    // KeptPinned, Deskbar task 074a1efc, Petre: "i want the pinned items to not be hidden when they're snoozed") and leaves
    // it out of the Snoozed group, so its one line is in Pinned on top, with the moon mark and All for its tab.
    static bool PinnedOnTop(TaskItem task, InboxSection own) => task.PinnedOnTop && own is not (InboxSection.Matches or InboxSection.Snoozed or InboxSection.WaitingOnOthers);

    // Where a block is drawn, from the section its state gives it (own) and its mark (Deskbar task d696b5fd):
    //   * Stuck, when its session stopped mid-step on a click of his (IsStuck), pinned or not, with others or not;
    //   * With others, only while it waits on him (ClaudeRuns.WaitsOnYou: a question, a merge, a deploy, ...). Petre: "when
    //     interacting with others, let tasks popup to the top when others are waiting on me". The first thread with someone
    //     pins the task (TaskBoard.AddIssue), and that pin used to keep it on top the whole time, waiting on him or not; now
    //     the pin only says "lift it while they wait on you", and the rest of the time it sits where its state puts it, its
    //     rose edge still telling it apart (TasksWindow.InboxLine);
    //     One exception keeps it on top in With others as before, because leaving would break a rule the pin keeps: one
    //     that CARRIES SUBTASKS (a pinned parent takes every subtask under it, a subtask's question included,
    //     TaskViews.NestsUnder; outside a pinned section that question would count in the parent's tab, not Needs you).
    //     A SNOOZED one is no longer an exception (Deskbar task a5dbeef0, Petre on a task waiting on a colleague: "should be
    //     out of my view, until [they respond] but easily searchable in its own project"): KeepsPinAsleep has the panel let
    //     it go to its workspace's Snoozed section in All, so it never reaches this rule asleep;
    //   * Pinned, for any other pinned task, as before;
    //   * else its own section.
    // Not for a line among the matches or in All's Snoozed section: no section applies there (PinnedOnTop's rule).
    static InboxSection TopOf(TaskItem task, InboxSection own, InboxMark mark, bool carriesSubtasks) =>
        own is InboxSection.Matches or InboxSection.Snoozed or InboxSection.WaitingOnOthers ? own
        : IsStuck(task, mark) ? InboxSection.Stuck
        : !PinnedOnTop(task, own) ? own
        : !task.WithOthers ? InboxSection.Pinned
        : ClaudeRuns.WaitsOnYou(mark) || carriesSubtasks ? InboxSection.WithOthers
        : own;

    /// <summary>
    /// Whether a pin keeps the task on top of the Inbox while it is snoozed (Deskbar task 074a1efc: "i want the pinned items
    /// to not be hidden when they're snoozed"). Not for a task with others (Deskbar task a5dbeef0): its pin came from the
    /// first thread with someone (TaskBoard.AddIssue) and only lifts it while they wait on him (TopOf, Deskbar task
    /// d696b5fd). Snoozed, it waits on them, so it goes out of view to the end of its own workspace in All, under Snoozed,
    /// where its own workspace keeps it (a search by its id finds it too). The snooze ends by itself once they answer and the session asks him something or
    /// its status changes (TaskBoard.Woken), and then it is back on top. TasksBoard.View's KeptPinned asks this.
    /// </summary>
    // Nor a task waiting on others (Deskbar-reports #137, the owner's pick B): out of view like a snoozed task with others,
    // for the same reason, whether he pinned it or its first thread did. It is All's "Waiting on others" line instead.
    public static bool KeepsPinAsleep(TaskItem task) => task.Status != TaskStatus.WaitingOnOthers && (!task.IsSnoozed || !task.WithOthers);

    /// <summary>
    /// Whether the panel lists a pinned task on top past its assignee, status, goal, Claude and merge filters (Deskbar task
    /// 5fb35a17), while <paramref name="shown"/>, the workspace filter resolved for this draw, admits it. A task with others
    /// is pinned as well (TaskBoard.AddIssue), so this holds for the With others section as for Pinned.
    /// </summary>
    // THE WORKSPACE SWITCH NARROWS THE PINS (Deskbar task 314d905f). Until then a pin showed past it too, so with the iam.ge
    // group picked the top of the Inbox was a screenful of GPH's and BackendAPITasks' tasks. Petre asked for the group's own
    // under With others, "and maybe the ones that are pinned as well". The other filters say what KIND of task to list, and
    // a pin outranks that; the switch says which place he is looking at, and Everywhere still shows every pin.
    public static bool KeepsPin(TaskItem task, TaskWorkspaceFilter shown) =>
        task is { PinnedOnTop: true, IsOpen: true, AwaitsFinishedClose: false } && KeepsPinAsleep(task) && shown.Admits(task);

    /// <summary>
    /// Whether the task's session has stopped mid-step until the user clicks (Deskbar task d696b5fd, see the Stuck
    /// section): a permission card on show (<paramref name="mark"/> is <see cref="InboxMark.AsksPermission"/>), a dialog
    /// read off the session's screen (ScreenQuestion), a permission or MCP dialog the Notification hook put on the task
    /// (SessionPrompt.IsStuckQuestion), or the MCP servers question a start waits on (McpQuestion). A question Claude asked
    /// itself (`task ask`, AskUserQuestion, a plan to approve) is not: it is a decision, and stays among the questions.
    /// The bar and the task windows alert the user for these (ClaudeRuns.Alerts), not for every question.
    /// </summary>
    // The question branches need the "?" mark: once he has replied (MarkOf turns the mark to Claude's turn, the line goes
    // to Replied) the session is no longer waiting on him, so the line must not stay in Stuck or glow again.
    public static bool IsStuck(TaskItem task, InboxMark mark) =>
        task.IsOpen && !task.IsSnoozed
        && (mark == InboxMark.AsksPermission
            || mark == InboxMark.Asks && (ScreenQuestion.Asks(task) || McpQuestion.Asks(task)
                || task.Status == TaskStatus.WaitingOnYou && task.Question.Map(SessionPrompt.IsStuckQuestion).GetValueOrDefault(false)));

    /// <summary>
    /// Whether a section is one of those drawn on top of every tab: Stuck (Deskbar task d696b5fd), Pinned (task be98c892) and With others (Deskbar task
    /// f196b3b9), which is Pinned for a task other people or their Deskbars are involved in. Every rule that holds for the pinned lines (every
    /// tab holds them, they count in their own tab, the workspace groups leave them first and ungrouped) asks this.
    /// </summary>
    // Stuck (Deskbar task d696b5fd) is the third: drawn on top of every tab for the same reasons, though nobody pinned it.
    public static bool IsPinned(InboxSection section) => section is InboxSection.Stuck or InboxSection.WithOthers or InboxSection.Pinned;

    // A question whose mark says it only waits for his deploy moves from Questions to Deploys (task 1f6ae26e, see the
    // section's comment). Asked of the mark, so the section can never disagree with the ring the line shows: a merged task asking
    // with answer buttons, or one whose session said it cannot check the deploy, stays a question here as in MarkOf.
    static InboxSection ForDeploy(InboxSection section, InboxMark mark) =>
        section == InboxSection.Questions && mark == InboxMark.WaitsForDeploy ? InboxSection.Deploys : section;

    // A question that only asks for his merge moves from Questions to Merges (task fc4c01dd, see the section's comment).
    // Asked of the mark, as ForDeploy is, so the section never disagrees with the merge glyph: a merge ask he has replied
    // to shows Claude's turn (MarkOf ranks the reply above the glyph) and goes on to Replied, and one with answer buttons
    // is a plain question and stays. The red main's owner (task ac76f81c, `fixesRedMain`) goes above the rest, to Fixes red
    // main: its merge is the one the other tasks on that repository wait for.
    static InboxSection ForMergeAsk(InboxSection section, InboxMark mark, bool fixesRedMain) =>
        section == InboxSection.Questions && mark == InboxMark.ReadyToMerge
            ? fixesRedMain ? InboxSection.FixesRedMain : InboxSection.Merges
            : section;

    // A question Petre has replied to leaves Questions for the Claude tab's Replied section (task 1500626c, see the
    // section's comment). Asked of the mark, as ForDeploy is, so the section and the mark MarkOf gives a replied question
    // (working or idle, never the "?" bubble) cannot disagree. Only a question moves: a deploy wait he commented on stays
    // under To deploy, since the deploy is still his, and a permission question still holds Claude mid-step.
    // The one exception is a recheck he pressed (task d2ad43c0, MarkOf's `rechecking`): while its turn runs the deploy wait
    // wears the working mark and so sits here, and it goes back to To deploy when the turn ends.
    static InboxSection ForReply(InboxSection section, InboxMark mark) =>
        section == InboxSection.Questions && mark is InboxMark.Working or InboxMark.Idle ? InboxSection.Replied : section;

    // A task waiting for someone else's merge goes to Waiting for merge (see the section's comment). Asked of the mark, as
    // ForDeploy is. It moves from the working and idle lines and from its quadrant (its session has ended, so the List draws
    // it there); a task held for a slot under the cap stays under Waiting for a slot, since it is about to run.
    static InboxSection ForMerge(InboxSection section, InboxMark mark) =>
        mark == InboxMark.WaitsForMerge
        && section is InboxSection.WorkingNow or InboxSection.Idle or InboxSection.DoFirst or InboxSection.Plan or InboxSection.QuickOnes or InboxSection.Someday
            ? InboxSection.WaitingForMerge : section;

    // A task the machine-busy hold keeps back goes to Machine busy (task 635f96d2, see the section's comment). Asked of the
    // mark, as ForMerge is, so the section and the chip never disagree. It moves from wherever the List drew it among
    // Claude's work and the quadrants: a paused session from Working now or Idle, a queued start from Waiting for a slot
    // (WaitsForSlot reads the same "Waits to start: " line) or from its quadrant or Not started. The marks MarkOf ranks
    // above it (a question, a finished task, a limit stop, a quiet hand-back) keep their sections, and so does the Matches
    // list, where no section applies.
    static InboxSection ForMachine(InboxSection section, InboxMark mark) =>
        mark == InboxMark.MachineBusy && section != InboxSection.Matches && TabOf(section) != InboxTab.NeedsYou
            ? InboxSection.MachineBusy : section;

    // A task Petre held by hand goes to Held by you (task 5e98db4d, see the section's comment). Asked of the mark, as
    // ForMachine is, so the section and the hand never disagree: it moves from Idle, Not started, its quadrant or Waiting
    // for a slot, and the marks MarkOf ranks above it (a question, a finished task, a quiet hand-back) keep their sections.
    static InboxSection ForHeld(InboxSection section, InboxMark mark) =>
        mark == InboxMark.HeldByYou && section != InboxSection.Matches && TabOf(section) != InboxTab.NeedsYou
            ? InboxSection.HeldByYou : section;

    // A task whose start is in flight goes to Starting (task 03b603f9, see the enum's comment): asked for, its session not
    // found yet (ClaudeSessions.Starting). It wins over every other section but Matches (a closed or snoozed task under its
    // own filter), as the run chip's "starting" wins over every other phase (ClaudeRuns.PhaseOf): the press he just made is
    // the newest news about the task. In practice it moves a new task from Not started, its quadrant or Idle; once the
    // session is found the line is Working now (or Waiting for a slot, if the cap holds it), still on top. The mark is left
    // as MarkOf gives it, so this only decides where the line is drawn, not what it shows.
    // A FRESH START WAITING FOR ITS FIRST TURN (Deskbar task 517b54c2, `freshStart`, ClaudeSessions.AwaitsFirstTurn): its
    // session is listed and joined, but no turn of it is seen yet, so the line would fall to Idle, Not started or its
    // quadrant for a few seconds before it shows under Working now, and to Petre the task he had just added vanished. It
    // stays under Starting meanwhile, but ONLY out of those quiet sections (QuietBeforeFirstTurn): a permission prompt, a
    // question, a usage-limit stop, a quiet hand-back, the busy machine or his hold keep their own sections, since each is
    // news he must see, and a fresh start must never hide one.
    static InboxSection ForStarting(InboxSection section, TaskItem task, Func<TaskItem, bool>? starting, Func<TaskItem, bool>? freshStart = null) =>
        section == InboxSection.Matches ? section
        : starting?.Invoke(task) == true ? InboxSection.Starting
        : QuietBeforeFirstTurn(section) && freshStart?.Invoke(task) == true ? InboxSection.Starting
        : section;

    /// <summary>
    /// The sections a task just started can pass through before its first turn is seen (Deskbar task 517b54c2): Idle, Not
    /// started and the four quadrants. Only out of these does a fresh start stay under Starting (see ForStarting).
    /// </summary>
    public static bool QuietBeforeFirstTurn(InboxSection section) =>
        section is InboxSection.Idle or InboxSection.NotStarted or InboxSection.DoFirst or InboxSection.Plan or InboxSection.QuickOnes or InboxSection.Someday;

    /// <summary>
    /// Claude's work that no session has taken up yet (task 72358c2f): open, assigned to Claude, no session ever on it.
    /// Its line wears <see cref="InboxMark.NotStarted"/> and sits under the Claude tab's "Not started", never among the
    /// notes, which are Petre's own (a task assigned to him with no session).
    /// </summary>
    public static bool NotStarted(TaskItem task) => task is { IsOpen: true, IsClaudes: false } && task.Assignee.IsClaude;

    // Handed back to the user because its session went quiet, and still the user's (any change of assignee or status
    // clears the mark; TaskBoard.Change).
    // A helper (Deskbar task 2cac9192) is never handed back, so it never shows as Went quiet either.
    static bool HandedBack(TaskItem task) => task.HandedBack.HasValue && task.Assignee.IsMe && task.IsOpen && !task.IsHelper;

    /// <summary>
    /// A task's state mark (spec, "A line"). Waiting on you is the question bubble, or the warning triangle when the
    /// question is Deskbar's own "could not be restarted" (SessionKeeper.GivenUp); handed back is the triangle too; Done is
    /// the filled disc, or the ring while its change does not run here yet; a task waiting for the usage limit is the
    /// arrow against a ceiling (task ff885580); a live session is working or idle by <paramref name="busy"/>; a Claude task with no live session is idle
    /// (the pause sign; its text line says "no live session"); a task no session ever worked on is a note, the empty box.
    /// </summary>
    // A permission question on show (asksPermission, Allow / Deny from a task's page) outranks every
    // mark but closed and snoozed: the shield.
    // `unchecked` (task 485ba96b): the delivery is DeliveryStage.Unchecked, its session cannot check the deploy. Asked of
    // the delivery rather than read from TaskItem.DeployUnknown (review finding): the field stands while a pull request
    // is still open or not asked about yet, and the mark must agree with the chip and the tick, which follow the stage.
    // `replied` (task 1500626c): his reply is the last word on the question, so the line shows Claude's turn, working or
    // idle as its sessions are, not the "?" bubble. Below the deploy wait: a merged change waiting for his deploy is still
    // his step whatever he wrote. Above the merge glyph: "merge it after you fix X" is a reply for Claude to act on.
    // `waitsForMerge`: whether one of the task's own pull requests is known to be open (HasOpenPullRequest). Asked last,
    // only where the mark would otherwise be Idle, so a working session, a question or a limit stop still shows as before;
    // none leaves every such task idle.
    // The line's time (SinceOf) is its last update, as Idle's: when it went quiet waiting, not when the pull request opened.
    // `waitsForMachine` (task 635f96d2): the machine-busy hold keeps the task back (MachineLoadReport.WaitsForMachine). Asked
    // right after the usage limit, the other hold, and before the note's and Not started's marks, since a queued start has
    // no session yet. A session the list shows working anyway (`busy` says yes: the pause was sent and its step is not
    // over, or it was typed into by hand) keeps the working mark: it is not held while it runs. With no busy test (the bar
    // before its first list) the hold's own line decides.
    // `waitsForSlot` (task 0a64f87a): the start or resume waits for a free slot under the cap (the panel's test for its
    // "Waiting for a slot" section, so the mark and the section agree). Asked right after the two holds, which name a
    // reason that outlasts a free slot, and for the same cause before Not started's ring: a queued start has no session
    // yet. A session the list shows working keeps the working mark, as with the machine.
    // `rechecking` (task d2ad43c0): Claude is at work on a recheck he pressed (RepliedTasks.RecheckUnderWay). A deploy wait
    // shows the working mark meanwhile; a question or merge ask already does through `replied`, which counts the press.
    public static InboxMark MarkOf(TaskItem task, Func<TaskItem, bool> stoppedOnLimit, Func<TaskItem, bool>? busy = null,
        Func<TaskItem, bool>? hollow = null, Func<TaskItem, bool>? asksPermission = null, Func<TaskItem, bool>? @unchecked = null,
        Func<TaskItem, bool>? replied = null, Func<TaskItem, bool>? waitsForMerge = null, Func<TaskItem, bool>? waitsForMachine = null,
        Func<TaskItem, bool>? waitsForSlot = null, Func<TaskItem, bool>? rechecking = null) =>
        task.Status == TaskStatus.Closed ? InboxMark.Closed
        : task.IsSnoozed ? InboxMark.Snoozed
        // Waiting on others (Deskbar-reports #137): its own mark, the hourglass. A session that is resumed on it joins and
        // makes it In progress (TaskBoard.Join), so a working session never wears this mark for long.
        : task.Status == TaskStatus.WaitingOnOthers ? InboxMark.WaitsOnOthers
        : asksPermission?.Invoke(task) == true ? InboxMark.AsksPermission
        : task.Status == TaskStatus.WaitingOnYou ? SessionKeeper.GivenUp(task) ? InboxMark.WentQuiet
            // Merged, not running yet and no answer buttons: waiting for his deploy, not a question (task 1565789d,
            // DeployWait). `hollow` is the task's delivery: for a task that is not Done it is shipping only when merged.
            // A hand-over the session marked (`task ask --deploy`, task a87891ca) waits for the deploy too.
            // A deploy its session already said it cannot check (task 485ba96b) is not waiting for his deploy: a plain
            // question asked after it stays a question.
            : DeployWait.Waits(task.Status, hollow?.Invoke(task) == true && @unchecked?.Invoke(task) != true, task.QuestionOptions.Count, task.AwaitsDeploy)
                // ...except while Claude is at work on a recheck he pressed (task d2ad43c0, RepliedTasks.RecheckUnderWay):
                // the working mark, so the press shows. Only his recheck, not any reply: the deploy is still his step, and
                // the wait's mark comes back the moment the recheck's turn ends.
                ? rechecking?.Invoke(task) == true ? InboxMark.Working : InboxMark.WaitsForDeploy
            // TaskViews.AtWork leaves a waiting task out, so a live session is asked for here directly. With a busy test its
            // word decides alone: it counts a session Deskbar is taking his reply to (task 573d3323), which is not live yet
            // while its cold conversation is compacted first.
            : replied?.Invoke(task) == true ? (busy is null ? task.Sessions.Any(s => s.IsLive) : busy(task)) ? InboxMark.Working : InboxMark.Idle
            // A question that only asks for a merge (task b99e5596): the merge glyph, not the "?" bubble.
            : AskedPullRequests.AsksMerge(task) ? InboxMark.ReadyToMerge
            : InboxMark.Asks
        // A Done task Claude is at work on right now shows the working mark (task 9b7ac449, DoneAtWork).
        : task.Status == TaskStatus.Done && DoneAtWork(task, busy) ? InboxMark.Working
        // Not running yet, and its session said it cannot check the deploy (task 485ba96b): the mark that says so.
        : task.Status == TaskStatus.Done ? @unchecked?.Invoke(task) == true ? InboxMark.DeployUnchecked
            : hollow?.Invoke(task) == true ? InboxMark.FinishedNotRunning : InboxMark.Finished
        : HandedBack(task) ? InboxMark.WentQuiet
        // Held by hand (task 5e98db4d): a plain hold of Petre's, asked before the three waits since it outlasts each of
        // them (a held task's queued start stays held when a slot frees). Not a hold until the limits are back, which
        // stoppedOnLimit below reads as the usage's. A session the list shows working anyway (he typed into it) keeps the
        // working mark, as with the machine: it is not held while it runs.
        : ReserveStop.IsHeld(task.StatusLine) && busy?.Invoke(task) != true ? InboxMark.HeldByYou
        // Asked before the note's mark (task ff885580): a start the usage keeps back is written on a task that may have no
        // session yet, and its line should say "the limit" as its section does, not show the note's tick box.
        : stoppedOnLimit(task) ? InboxMark.UsageLimit
        : waitsForMachine?.Invoke(task) == true && busy?.Invoke(task) != true ? InboxMark.MachineBusy
        : waitsForSlot?.Invoke(task) == true && busy?.Invoke(task) != true ? InboxMark.WaitsForSlot
        // Claude's with no session yet is not a note (task 72358c2f): a note is one of Petre's own.
        : NotStarted(task) ? InboxMark.NotStarted
        : !task.IsClaudes ? InboxMark.Note
        : TaskViews.AtWork(task) && (busy?.Invoke(task) ?? true) ? InboxMark.Working
        // An open pull request and nothing asked of him: it waits for someone else's merge.
        : waitsForMerge?.Invoke(task) == true ? InboxMark.WaitsForMerge
        // MERGED, NOT RUNNING YET (Deskbar task 4eb1c69b; Petre, on a merged task's pause ring: "this isn't the right
        // icon; should be pr merged, waiting for deploy. maybe a green pr", then option A of the mockup,
        // https://claude.ai/artifact/6AgPVhwjcdkMiYVwkWkvps). Its pull request merged and its change does not run yet
        // (its release run or its deploy is still to come), nothing is asked of him and no turn is in flight: the green
        // merged glyph instead of Idle's pause ring, which read as a parked session. `hollow` for a task that is not Done
        // is true only for Merged (or Unchecked, merged too), never for an open pull request (RunningChanges.Arrived), so
        // this cannot claim a merge that has not happened. The line keeps its Idle section: only the mark changes.
        : hollow?.Invoke(task) == true ? InboxMark.MergedNotRunning
        : InboxMark.Idle;

    /// <summary>
    /// Whether at least one of the task's own pull requests (TaskItem.PullRequests, not its deploy pull requests) is known
    /// to be open right now, by <paramref name="stateOf"/> (TaskService.StateOf in the app). Unknown is not open.
    /// </summary>
    // THE SOURCE IS RunningChangeWatch's ANSWERS (TaskService.StateOf), not the repository watch's memory (RepoWatchState
    // .Seen). Both ask GitHub already, so this adds no call and no timer. RunningChangeWatch asks about the pull requests of
    // every task that is not closed, at start and every minute while one is open, and a changed answer pulses
    // TaskService.Changed, which redraws the lines. Seen covers only the tasks in flight, stays empty while sessions do not
    // keep their tasks, and redraws nothing when it changes. Neither is saved: after a restart the mark comes back with the
    // watch's first look, within about a minute. No answer (gh missing, signed out, not asked yet, or a build whose version
    // names no commit, which gets no RunningChangeWatch) is not open, so the task stays Idle as it was.
    public static bool HasOpenPullRequest(TaskItem task, Func<PullRequestLink, Maybe<PullRequestState>> stateOf) =>
        task.PullRequests.Any(link => stateOf(link).Map(state => state == PullRequestState.Open).GetValueOrDefault(false));

    /// <summary>
    /// The text of a pull request's chip in a task's page header: its label (<c>repo #12</c>), then, when GitHub's last answer
    /// is known (<paramref name="state"/>, TaskService.StateOf in the app), the state in words: <c>repo #12 · merged</c>.
    /// No answer yet draws the bare label.
    /// </summary>
    public static string PullRequestChipLabel(PullRequestLink link, Maybe<PullRequestState> state) =>
        state.Map(s => s switch
        {
            PullRequestState.Open => $"{link.Label} · open",
            PullRequestState.Merged => $"{link.Label} · merged",
            PullRequestState.Closed => $"{link.Label} · closed",
            _ => link.Label,
        }).GetValueOrDefault(link.Label);

    // A DONE TASK WITH A SESSION AT WORK SHOWS CLAUDE WORKING (task 9b7ac449, 2026-11-29). Petre, with a screenshot of a
    // finished parent's page reading "Finished. Waits for its 9 open subtasks" under the done tick while a session on it
    // was busy with a probe: "running session should show progress, not done". Done stays the task's status (a reply
    // from him, a deploy check or a pull request watch runs a turn on a Done task without making it unfinished, the
    // briefing's rule), so only the mark changes, and only while the turn runs: when it ends the tick comes back.
    //
    // Only on the session list's word (`busy` given and yes). With no busy test (the bar, which has no session list, or
    // the panel before its first list) a live session is how every Done task sits until its session ends, so counting it
    // as working, as the rest of MarkOf does for a task in progress, would turn every finished line into a spinner.
    // The line keeps its place among the finished tasks (SectionOf reads the List's group, not the mark), so it does not
    // jump between sections at every turn. The page's own copy of this rule is TasksWindow.MarkOfRow.
    //
    // NO LIVE SESSION NEEDED (task 573d3323, 2026-11-30, Petre: "working session shows the chip for done, when it should
    // say working immediately"). He wrote on a finished task whose session had ended; Deskbar compacts a cold conversation
    // before it resumes it with the message, and for that minute or two no session was live, so the tick stayed. `busy`
    // says yes only for a live session the list shows working or for one Deskbar is taking a message to
    // (ClaudeTaskActions.WorkingCount, ClaudeSessions.TakingMessage), so asking for a live session here as well only kept
    // the second case out.
    static bool DoneAtWork(TaskItem task, Func<TaskItem, bool>? busy) =>
        busy is not null && busy(task);

    /// <summary>
    /// The mark a task's PAGE shows, given the mark its line (or MarkOfRow) gives and whether the chat the page follows
    /// shows a turn under way in a live session: a finished mark becomes <see cref="InboxMark.Working"/> while that turn
    /// runs, every other mark is kept.
    /// </summary>
    // A FINISHED TASK'S PAGE TAKES ITS OWN CHAT'S WORD (task 6664f5e3, 2026-12-04, Petre with a screenshot: "working
    // shouldn't be closed"). He asked a follow-up on a finished task. Its session ran `task done` on it, opened a new task
    // for the follow-up, joined that one and went on working in the same turn. The page still follows that session's
    // transcript, so its chat said "Working · thinking", while the header said "Finished. Check it and close" above a
    // "Close task" row: the line's mark (DoneAtWork) asks the session list about the sessions ON THIS TASK, and the
    // session had just left it. Measured in the trace: `task done` 15:14:35, the turn's Stop 15:15:03.
    // The page draws both, so the two must agree, and the chat's is the word he reads. So while the transcript the page
    // follows shows a turn (ChatProgress.Working, a live session only, as the chat's working line asks), a finished mark
    // turns to Working: "Claude is working", the turning icon, and no "Close task" row (DrawInboxPage). When the turn ends
    // the finished mark and its Close come back. Only the finished marks change: a question, a deploy wait or a limit stop
    // says something the turn does not undo, and a task in progress already reads Working or Idle by the session list.
    // The line in the list keeps the session list's answer: the session works for another task now, and a line spinning
    // for a task nobody works on would mislead in the other direction.
    public static InboxMark WithTurnUnderWay(InboxMark mark, bool turnUnderWay) =>
        turnUnderWay && mark is InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked ? InboxMark.Working : mark;

    // A WORKING CHIP BESIDE A MARK THAT OUTRANKS WORKING (Deskbar task 01ef5f52, Petre: "task working should have a working
    // chip, maybe on top of the pr sign"). His screenshot: a task page saying "Waits for your merge" under the merge glyph,
    // while its session was rebasing and force-pushing the pull request, the chat's working line turning at the bottom. The
    // mark is right to stay: the merge is still his to do (MarkOf puts a question, a merge or a deploy wait before Working,
    // and WithTurnUnderWay leaves them alone for that reason). What was missing is that Claude is busy meanwhile, so a merge
    // pressed now would land a commit the session is about to replace. So the page keeps the mark and adds a Working chip
    // (TasksWindow.InboxPage, PageTop), and a small turning badge over the tile's glyph.
    // These are the marks that can hide a session at work: the ones MarkOf decides before Working for a task with a live
    // session. Not AsksPermission (the session is held on his yes, not working), not Snoozed or Closed (he put it away),
    // and not the finished marks, which WithTurnUnderWay already turns into Working itself.
    public static bool HidesWork(InboxMark mark) =>
        mark is InboxMark.Asks or InboxMark.ReadyToMerge or InboxMark.WaitsForDeploy or InboxMark.WentQuiet;

    /// <summary>
    /// Whether a task's page shows the Working chip beside its mark: the mark is one that hides a session at work
    /// (HidesWork), and a session on the task works now (the session list) or the chat the page follows shows a turn.
    /// </summary>
    public static bool WorksBehindMark(InboxMark mark, bool sessionWorking, bool turnUnderWay) =>
        (sessionWorking || turnUnderWay) && HidesWork(mark);

    /// <summary>
    /// When the state a mark shows began, for the line's time: since it asked (WaitingSince, else Raised), since it was
    /// handed back, since it finished (Raised, which becoming Done sets; UpdatedAt moves with every comment), since its
    /// last update while Claude has it, since it was added for a note.
    /// </summary>
    public static DateTimeOffset SinceOf(TaskItem task, InboxMark mark) => mark switch
    {
        InboxMark.Asks or InboxMark.ReadyToMerge or InboxMark.WaitsForDeploy => task.WaitingSince.GetValueOrDefault(task.Raised),
        InboxMark.WentQuiet => task.HandedBack.HasValue ? task.HandedBack.Value : task.WaitingSince.GetValueOrDefault(task.Raised),
        InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked => task.Raised,
        InboxMark.Note or InboxMark.NotStarted => task.Created,
        _ => task.UpdatedAt,
    };

    /// <summary>
    /// How many filters are on in the Filter sheet, for its button ("Filter · 2"): a status other than Open, the Claude
    /// switch, a workspace picked by name (All and "this workspace" are the header's own switch), an assignee, a goal, and
    /// the Subtasks checkbox unticked, and the "By workspace" checkbox unticked while it has something to undo: only under
    /// Everywhere does the Inbox group by workspace (task 522f234d), so under "This workspace" or a picked workspace the
    /// unticked box changes no line and is not counted.
    /// </summary>
    // The hiding filters (see Hiding) plus the two that only arrange: folded subtasks and the unticked "By workspace" box.
    // The group button (task 6f96cb6e) groups too, but only on a workspace in a group, which this cannot see: the caller
    // passes the box as unticked only where it would group (TasksBoard.WithInbox), and the choice lets it through here.
    public static int FiltersOn(TaskFilter status, ClaudeSessionFilter claude, TaskWorkspaceFilter where, TaskAssigneeFilter who,
        TaskGoalFilter goal, bool subtasksFolded, bool workspacesUngrouped, bool waitingForMerge = false, bool onServer = false,
        bool withPerson = false) =>
        Hiding(status, claude, where, who, goal, waitingForMerge, onServer, withPerson).Count
        + new[] { subtasksFolded, workspacesUngrouped && (where.Any || where.FollowsCurrentGroup) }.Count(on => on);

    /// <summary>
    /// The filters in force that HIDE tasks, in the Filter sheet's order: a status other than Open, the Claude switch, a
    /// workspace picked by name, an assignee and a goal. Each gets a chip under the Inbox's header while the sheet is folded
    /// (task e11a8854). Folded subtasks and the "By workspace" box are left out: they arrange lines and hide no task.
    /// </summary>
    // TASK e11a8854. Petre saw Needs you fall from over 100 to 40 and asked why: the Claude switch was on, which lists only
    // the tasks with a live session, so every Done task left the tab. The folded sheet said only "Filter · 2". Petre: "it
    // should be clear that there's a filter applied when it's collapsed", and he picked option C of the mockup
    // (https://claude.ai/artifact/7stEVc5XRD1gTqjwaqngf3): a chip per hiding filter, each with its own ×, and "of N" on the
    // cards the filters shrink. "This workspace" and "Everywhere" are the header's own switch, on show already, so neither
    // is a chip; a workspace picked by name from the sheet is.
    // The "Waiting for merge" chip (Deskbar task 4d890f8c) hides tasks as the Claude switch does, so it is counted and gets
    // its own chip, right after the switch as in the sheet. A trailing optional parameter: the callers that predate it
    // keep their meaning (no such filter).
    // The server filter (task 5602b339, HostFilter) hides tasks the same way and comes right after it, also as a trailing
    // optional parameter. So does the person filter (Deskbar task 8de0db06, PersonFilter), right after it.
    public static IReadOnlyList<InboxFilter> Hiding(TaskFilter status, ClaudeSessionFilter claude, TaskWorkspaceFilter where,
        TaskAssigneeFilter who, TaskGoalFilter goal, bool waitingForMerge = false, bool onServer = false, bool withPerson = false) =>
        new[]
        {
            (Filter: InboxFilter.Status, On: status != TaskFilter.Open),
            (Filter: InboxFilter.Claude, On: claude != ClaudeSessionFilter.Off),
            (Filter: InboxFilter.WaitingForMerge, On: waitingForMerge),
            (Filter: InboxFilter.Host, On: onServer),
            (Filter: InboxFilter.Person, On: withPerson),
            (Filter: InboxFilter.Workspace, On: !where.Any && !where.Follows),
            (Filter: InboxFilter.Assignee, On: who.Kind.HasValue),
            (Filter: InboxFilter.Goal, On: !goal.Any),
        }.Where(x => x.On).Select(x => x.Filter).ToArray();
}
