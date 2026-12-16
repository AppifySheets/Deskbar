using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE BAR'S KIND BUTTONS, pure (Deskbar task a0dabf4c; Petre: "only show notes in my main bar, give tasks a button with a
// number and summary", and he picked option C of the mockup, https://claude.ai/artifact/8XGmU4pJbUePhRCjJCK5c8: "one small
// button per kind"). The bar's list keeps only his notes (tasks no Claude session ever worked on). Every Claude task the
// bar used to draw as a line (the ones assigned to him: Ruling 57, FloatingBar.NeedsYou) is counted instead, by what it
// waits on, and each kind with at least one task is one small button above the notes: "9 questions", "15 to merge",
// "9 to deploy", "58 finished", "30 working". A press opens the tasks panel at that kind's section (FloatingBar.KindButtons.cs).
// Since task 700c05fa a kind folds into its button only once the bar is full, one kind at a time (FoldOrder, below);
// until then its tasks are lines like the notes.
//
// THE KIND COMES FROM THE LINE'S MARK (InboxTabs.MarkOf, the mark the bar's own lines and the panel's Inbox already draw),
// so a button can never count a task under a word its line in the panel contradicts. The mapping:
//   questions   Asks, AsksPermission and WentQuiet: something stops until he answers (a permission held mid-step, a
//               question, a session that went quiet and handed the task back);
//   to merge    ReadyToMerge: the question only asks for a pull request's merge (AskedPullRequests.AsksMerge);
//   to deploy   WaitsForDeploy: merged, waiting for his deploy (DeployWait);
//   finished    Finished, FinishedNotRunning and DeployUnchecked: Done, waiting for him to close it;
//   working     Working, Idle, UsageLimit and MachineBusy (task 635f96d2): a Claude task assigned to him that is still in progress. It waits on
//               nothing from him, so it comes last and in the quiet ink, but it was on the bar, so it is counted.
//               While the session list is read, the bar narrows this to the turns in flight, on a task of any
//               assignee, so it agrees with the footer's running count (task f32b14d0, FloatingBar.KindLinesOf).
// A note, a closed and a snoozed task have no kind: the bar never counts them (a snoozed task is off the bar until it
// comes back, FloatingBar.Lines).
//
// ORDER is the enum's: what stops work first, the Inbox's own order of sections (Questions before Merges before Deploys
// before Finished, then the Claude tab).
public enum BarKind { Questions, ToMerge, ToDeploy, Finished, Working }

/// <summary>One kind button: the kind and how many tasks it counts (never zero: a kind with none has no button).</summary>
public sealed record BarKindCount(BarKind Kind, int Count);

public static class BarKinds
{
    /// <summary>The kind a line's mark puts it under, or none for a mark the buttons never count (see the header).</summary>
    public static Maybe<BarKind> KindOf(InboxMark mark) => mark switch
    {
        InboxMark.Asks or InboxMark.AsksPermission or InboxMark.WentQuiet => BarKind.Questions,
        InboxMark.ReadyToMerge => BarKind.ToMerge,
        InboxMark.WaitsForDeploy => BarKind.ToDeploy,
        InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked => BarKind.Finished,
        // A queued line (task 0a64f87a, InboxMark.WaitsForSlot) is Claude's work that runs by itself, as the two holds are.
        // A task Petre held by hand (task 5e98db4d, InboxMark.HeldByYou) falls under "working" as the idle or not-started line
        // it used to wear did, so the bar keeps or sheds it exactly as before (FloatingBar.KindLinesOf).
        InboxMark.Working or InboxMark.Idle or InboxMark.MergedNotRunning or InboxMark.UsageLimit or InboxMark.MachineBusy or InboxMark.WaitsForSlot or InboxMark.HeldByYou => BarKind.Working,
        _ => Maybe<BarKind>.None,
    };

    /// <summary>
    /// The buttons for these marks: one per kind that has at least one, in the kinds' order, each with its count.
    /// </summary>
    public static IReadOnlyList<BarKindCount> Count(IEnumerable<InboxMark> marks) =>
        Count(marks.Select(KindOf).Where(kind => kind.HasValue).Select(kind => kind.Value));

    /// <summary>The buttons for these kinds, one per kind present, in the kinds' order, each with how often it occurs.</summary>
    public static IReadOnlyList<BarKindCount> Count(IEnumerable<BarKind> kinds) =>
        kinds.GroupBy(kind => kind).OrderBy(g => g.Key).Select(g => new BarKindCount(g.Key, g.Count())).ToArray();

    /// <summary>The words after the number: "question" or "questions", and the others, which read the same for any count.</summary>
    public static string WordsOf(BarKind kind, int count) => kind switch
    {
        BarKind.Questions => count == 1 ? "question" : "questions",
        BarKind.ToMerge => "to merge",
        BarKind.ToDeploy => "to deploy",
        BarKind.Finished => "finished",
        _ => "working",
    };

    /// <summary>
    /// What the "to merge" button adds when some of its merges turn a red main green (Deskbar task ac76f81c, RedMainFixes):
    /// ", 1 fixes red main" or ", 2 fix red mains"; empty for none. The other tasks on that repository wait for those
    /// merges, so the button says so rather than hiding them in its count.
    /// </summary>
    public static string RedMainWords(int fixes) => fixes switch
    {
        <= 0 => "",
        1 => ", 1 fixes red main",
        var n => $", {n} fix red mains",
    };

    /// <summary>The button's text: the count, then its words ("9 questions").</summary>
    public static string TextOf(BarKindCount kind) => $"{kind.Count} {WordsOf(kind.Kind, kind.Count)}";

    /// <summary>The mark a kind's button wears: the mark its lines carry most typically, so the icon matches the panel's.</summary>
    public static InboxMark MarkOf(BarKind kind) => kind switch
    {
        BarKind.Questions => InboxMark.Asks,
        BarKind.ToMerge => InboxMark.ReadyToMerge,
        BarKind.ToDeploy => InboxMark.WaitsForDeploy,
        BarKind.Finished => InboxMark.Finished,
        _ => InboxMark.Working,
    };

    // LINES UNTIL THE BAR IS FULL, THEN ONE KIND AT A TIME (Deskbar task 700c05fa, Deskbar-reports #25; Petre: "by default
    // all tasks live in the main bar, only when the bar gets full Claude's tasks are grouped as they are now", then option
    // B of the mockup, https://claude.ai/artifact/9uqN4uhJhzMhXUNgQFTCBy: "kind by kind"). Every Claude task that needs
    // him is a line while the lines fit. Once they do not, the kinds fold into their buttons one at a time, the least
    // urgent first, so what stops work stays readable longest and one task more folds one kind, not the whole bar:
    // working, finished, to deploy, to merge, and questions last. That is the enum's order backwards.

    /// <summary>The order the kinds fold into their buttons when the bar is full: the least urgent first.</summary>
    public static IReadOnlyList<BarKind> FoldOrder { get; } = Enum.GetValues<BarKind>().Reverse().ToArray();

    /// <summary>
    /// The kinds to fold: the shortest run of <see cref="FoldOrder"/> (none first) after which <paramref name="fits"/>
    /// says the bar's lines fit, or every kind when even that leaves them too many (the notes alone overflow).
    /// </summary>
    public static IReadOnlySet<BarKind> KindsToFold(Func<IReadOnlySet<BarKind>, bool> fits) =>
        Enumerable.Range(0, FoldOrder.Count + 1)
            .Select(n => (IReadOnlySet<BarKind>)FoldOrder.Take(n).ToHashSet())
            .FirstOrDefault(fits) ?? FoldOrder.ToHashSet();

    /// <summary>The Inbox tab a kind's tasks are listed under: Claude for the ones still working, Needs you for the rest.</summary>
    public static InboxTab TabOf(BarKind kind) => kind == BarKind.Working ? InboxTab.Claude : InboxTab.NeedsYou;

    /// <summary>
    /// The Inbox sections a kind's tasks sit in, in the panel's order: a press scrolls the panel to the first of these
    /// that is on show. A merge question has its own "To merge" section (task fc4c01dd, InboxTabs.ForMergeAsk).
    /// </summary>
    public static IReadOnlyList<InboxSection> SectionsOf(BarKind kind) => kind switch
    {
        // With others first (Deskbar task f196b3b9): its pinned questions sit above the Questions caption, and the press
        // scrolls to the first of these captions on show, so a person's question is never scrolled out of view by it.
        // Stuck before it (Deskbar task d696b5fd): the permissions and dialogs that stopped a session sit above both.
        BarKind.Questions => [InboxSection.Stuck, InboxSection.WithOthers, InboxSection.Permissions, InboxSection.Questions, InboxSection.WentQuiet],
        BarKind.ToMerge => [InboxSection.FixesRedMain, InboxSection.Merges],
        BarKind.ToDeploy => [InboxSection.Deploys],
        BarKind.Finished => [InboxSection.Finished],
        _ => [InboxSection.Starting, InboxSection.WorkingNow, InboxSection.WaitingForSlot, InboxSection.Replied, InboxSection.Idle, InboxSection.MachineBusy, InboxSection.UsageLimit, InboxSection.HeldByYou],
    };
}
