using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE BAR'S KIND BUTTONS, pure (Deskbar task a0dabf4c; Petre: "only show notes in my main bar, give tasks a button with a
// number and summary", and he picked option C of the mockup, https://claude.ai/artifact/8XGmU4pJbUePhRCjJCK5c8: "one small
// button per kind"). The bar's list keeps only his notes (tasks no Claude session ever worked on). Every Claude task the
// bar used to draw as a line (the ones assigned to him: Ruling 57, FloatingBar.NeedsYou) is counted instead, by what it
// waits on, and each kind with at least one task is one small button above the notes: "9 questions", "15 to merge",
// "9 to deploy", "58 finished", "30 working". A press opens the tasks panel at that kind's section (FloatingBar.KindButtons.cs).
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
        InboxMark.Working or InboxMark.Idle or InboxMark.UsageLimit or InboxMark.MachineBusy => BarKind.Working,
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

    /// <summary>The Inbox tab a kind's tasks are listed under: Claude for the ones still working, Needs you for the rest.</summary>
    public static InboxTab TabOf(BarKind kind) => kind == BarKind.Working ? InboxTab.Claude : InboxTab.NeedsYou;

    /// <summary>
    /// The Inbox sections a kind's tasks sit in, in the panel's order: a press scrolls the panel to the first of these
    /// that is on show. A merge question has its own "To merge" section (task fc4c01dd, InboxTabs.ForMergeAsk).
    /// </summary>
    public static IReadOnlyList<InboxSection> SectionsOf(BarKind kind) => kind switch
    {
        BarKind.Questions => [InboxSection.Permissions, InboxSection.Questions, InboxSection.WentQuiet],
        BarKind.ToMerge => [InboxSection.Merges],
        BarKind.ToDeploy => [InboxSection.Deploys],
        BarKind.Finished => [InboxSection.Finished],
        _ => [InboxSection.Replied, InboxSection.WorkingNow, InboxSection.Idle, InboxSection.WaitingForSlot, InboxSection.MachineBusy, InboxSection.UsageLimit],
    };
}
