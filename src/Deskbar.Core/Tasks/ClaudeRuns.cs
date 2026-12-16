using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE BAR'S "RUNNING · PENDING" CHIP, pure (Deskbar task bb7c200c; Petre: "starting a new task shouldn't open a new window
// immediately. let it start in the bg and show me a separate chip for all tasks that are running AND are pending so i can
// interact with the newly added task", then option A of the mockup, https://claude.ai/artifact/XuWMsG3TAp9skD9MBwxr4s:
// "let's do a").
//
// WHY A CHIP OF ITS OWN. An add box's start used to open the task's own window (task 2d3ccb8d) because once Claude joins,
// the task is assigned to Claude and leaves the bar: the kind buttons (BarKinds) count Petre's tasks, and "working" counts
// only the turns in flight. So the window was the only place the new task showed, and it landed on top of whatever he was
// doing. Now the start opens nothing, and this chip gathers every task Claude is running or about to run, whoever it is
// assigned to, so the task he just started is one press away (FloatingBar.RunChip.cs draws it and its list).
//
// WHAT COUNTS (the mockup's "What the chip counts"):
//   pending   a start in flight (ClaudeSessions.Starting: asked for, the session not found yet), a start or resume held
//             for a slot under the session cap or the pace (InboxSection.WaitingForSlot), one held for the usage limit
//             (InboxMark.UsageLimit), one the busy machine holds (InboxMark.MachineBusy, see below). Nothing runs yet, but
//             it will without him.
//   running   a live session on an open task, at work on a turn or idle between turns (TaskBoard.ClaudeStillWorking's
//             test, plus a Done task with a turn in flight, InboxTabs.DoneAtWork, which wears the working mark).
//
// THE MACHINE HOLD IS PENDING (Deskbar task e543e92e, option A of the question asked there; Petre: "27 17 vs whatever's at
// the top; what's running vs working?"). The chip was built before the machine-busy hold (task c454d19a) and never learned
// its mark, so the 33 tasks the Claude card's teal chip counted were split across both halves under the wrong words: a
// session paused until the load drops, its process still alive, read "running, idle", and a carry-on the busy machine
// keeps back (a message CommentWaker holds for a slot) read "pending, waiting for a slot". Neither said machine. Now a task
// wearing the MachineBusy mark is pending with the words "machine busy", whether its session is alive or not, so "running"
// means a session free to work, and the pending half holds every task the Claude card's teal chip counts.
// NOT COUNTED: anything waiting on him (a question, a permission, a went-quiet hand-back, a merge, a deploy, a Done task
// waiting to be closed). Those already have their own kind buttons, and a press there is the way to them. A start in flight
// is pending even on a task that still asks: the press just made is the newer news. A closed or snoozed task never counts.
//
// ORDER: pending before running (the mockup: "pending first"), and in each the newest first: the start Petre just made is
// at the top of the list.
//
// THE CHIP'S WORDS SAY WORKING AND IDLE APART (Deskbar task 2586d3a2). The chip once read "4 running · 2 pending", and
// "running" meant "a session is alive on the task", at work on a turn or idle between turns. The Claude card in the tasks
// panel counts only the tasks at work right now, so a chip reading "4 running" beside a card reading 0 looked like a bug
// when all four sessions were idle, waiting for a pull request to merge. Now the running half is split by the very words
// each list line already carries: "1 working · 3 idle · 2 pending", each part left out when its count is 0. Nothing else
// moved: the same tasks count, in the same phases and order; only TextOf reads the two words (WorkingWords, IdleWords,
// shared with WordsOf so they cannot drift apart).
//
// HELD BY YOU IS A PART OF ITS OWN (Deskbar task 5e98db4d, after report #81; Petre: "are there any tasks held by hand now?
// ... the tasks chip should tell me"). A task he held with Hold or `task hold` (InboxMark.HeldByYou) used to count as
// "idle" when its session was alive and not at all when it had none, so the chip could not say whether anything was held.
// Now every task wearing the hand is Held, with or without a session, listed last under "Held by you" and counted last in
// the words ("· 1 held"): it is neither running nor pending, since nothing runs it until he presses Start anyway or
// comments. A held task whose session he typed into wears the working mark, not the hand, and stays running.
public enum RunPhase { Pending, Running, Held }

/// <summary>
/// One task in the chip's list: its phase, the words after its title ("starting", "waiting for a slot", "usage limit",
/// "machine busy", "working", "idle", "held by you") and the moment its list order is taken from (see <see cref="ClaudeRuns.Order"/>).
/// </summary>
public sealed record RunEntry(Guid Id, string Title, RunPhase Phase, string Words, DateTimeOffset Since);

public static class ClaudeRuns
{
    // The two words of a running task's line: whether it has a turn in flight. The chip's text counts by them (TextOf).
    const string WorkingWords = "working";
    const string IdleWords = "idle";

    // The marks that mean the task waits on Petre: each has its kind button (BarKinds.KindOf), so this chip leaves it out.
    static readonly IReadOnlySet<InboxMark> WaitsOnYouMarks = new HashSet<InboxMark>
    {
        InboxMark.Asks, InboxMark.AsksPermission, InboxMark.WentQuiet, InboxMark.ReadyToMerge, InboxMark.WaitsForDeploy,
        InboxMark.Finished, InboxMark.FinishedNotRunning, InboxMark.DeployUnchecked,
    };

    /// <summary>
    /// Whether a line with this mark waits on the user: a question, a permission, a merge, a deploy, a session that went
    /// quiet, or a finished task to try. The chip leaves such a task out; a task window glows on the bar while its task
    /// wears one (task 65ddc874, TasksBoard.WindowGlow.cs).
    /// </summary>
    public static bool WaitsOnYou(InboxMark mark) => WaitsOnYouMarks.Contains(mark);

    /// <summary>
    /// Whether a task waiting on the user should also ALERT him (Deskbar task d696b5fd, Petre: "i want to be alerted to
    /// things i need to attend to, but not all questions", then pick A): its session is stuck on a click of his
    /// (InboxTabs.IsStuck), or other people are involved (TaskItem.WithOthers) and it waits on him. A task window glows on
    /// the bar only then (TasksBoard.WindowGlow.cs). Claude's own questions, a merge, a deploy or a finished task still wait
    /// on him and still count on the bar's kind buttons and in Needs you, but no longer blink: a blink for every question
    /// taught him to ignore the blink, and then it did not work for the permission that stopped a session mid-step.
    /// </summary>
    public static bool Alerts(TaskItem task, InboxMark mark) =>
        InboxTabs.IsStuck(task, mark) || task.WithOthers && WaitsOnYou(mark);

    /// <summary>
    /// The task's line in the chip's list, or none when the chip does not count it (see the header). <paramref name="mark"/>
    /// is the line's Inbox mark as the bar works it out (InboxTabs.MarkOf with the session list's busy test);
    /// <paramref name="starting"/> whether a start of it is in flight; <paramref name="waitsForSlot"/> whether a start or
    /// resume of it waits for a slot; <paramref name="busy"/> whether a session of it has a turn in flight.
    /// </summary>
    public static Maybe<RunEntry> EntryOf(TaskItem task, InboxMark mark, bool starting, bool waitsForSlot, bool busy) =>
        PhaseOf(task, mark, starting, waitsForSlot)
            .Map(phase => new RunEntry(task.Id, task.Title, phase, WordsOf(phase, mark, starting, waitsForSlot, busy), SinceOf(task, phase)));

    /// <summary>Pending or running, or none (see the header for the rules and their order).</summary>
    public static Maybe<RunPhase> PhaseOf(TaskItem task, InboxMark mark, bool starting, bool waitsForSlot) =>
        !task.IsOpen || task.IsSnoozed ? Maybe<RunPhase>.None
        : starting ? RunPhase.Pending
        : WaitsOnYou(mark) ? Maybe<RunPhase>.None
        // Held by hand (task 5e98db4d, see the header), session or not.
        : mark == InboxMark.HeldByYou ? RunPhase.Held
        // The machine hold before the slot: a carry-on it keeps back also waits in CommentWaker for a slot, and the machine
        // is the reason it does (task e543e92e, see the header).
        : mark is InboxMark.UsageLimit or InboxMark.MachineBusy or InboxMark.WaitsForSlot || waitsForSlot ? RunPhase.Pending
        : task.HasLiveSession && (task.Status != TaskStatus.Done || mark == InboxMark.Working) ? RunPhase.Running
        : Maybe<RunPhase>.None;

    // The words after the title: why a pending task does not run yet, or whether a running one has a turn in flight.
    static string WordsOf(RunPhase phase, InboxMark mark, bool starting, bool waitsForSlot, bool busy) =>
        phase == RunPhase.Held ? "held by you"
        : phase == RunPhase.Pending
            ? starting ? "starting" : mark == InboxMark.UsageLimit ? "usage limit" : mark == InboxMark.MachineBusy ? "machine busy"
                : waitsForSlot || mark == InboxMark.WaitsForSlot ? "waiting for a slot" : "pending"
            : busy || mark == InboxMark.Working ? WorkingWords : IdleWords;

    // The order's moment. Pending: the task's last change, which a start held back or just asked for has just made (a new
    // task's creation is its last change). Running: the newest session's join, so the session that started last is on top.
    static DateTimeOffset SinceOf(TaskItem task, RunPhase phase) =>
        phase == RunPhase.Running && task.Sessions.Count > 0 ? task.Sessions.Max(s => s.Joined) : task.UpdatedAt;

    /// <summary>The list's order: pending first, then running, then held (task 5e98db4d), each newest first.</summary>
    public static IReadOnlyList<RunEntry> Order(IEnumerable<RunEntry> entries) =>
        entries.OrderBy(e => e.Phase).ThenByDescending(e => e.Since).ToArray();

    /// <summary>
    /// The chip's words: "1 working · 3 idle · 2 pending · 1 held", in that order, each part left out when its count is 0
    /// ("4 idle", "2 pending"), or empty when there is nothing to count (then the chip is not drawn). Working and idle are
    /// the running tasks told apart by their words (<see cref="RunEntry.Words"/>); held is task 5e98db4d's part.
    /// </summary>
    public static string TextOf(IReadOnlyCollection<RunEntry> entries) =>
        string.Join(" · ", new[]
            {
                (Count: entries.Count(e => e.Phase == RunPhase.Running && e.Words == WorkingWords), Words: WorkingWords),
                (Count: entries.Count(e => e.Phase == RunPhase.Running && e.Words != WorkingWords), Words: IdleWords),
                (Count: entries.Count(e => e.Phase == RunPhase.Pending), Words: "pending"),
                (Count: entries.Count(e => e.Phase == RunPhase.Held), Words: "held"),
            }
            .Where(part => part.Count > 0).Select(part => $"{part.Count} {part.Words}"));
}
