using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A CARRY-ON SAYS WHAT HOLDS IT NOW (Deskbar task f60e7e6f, the answer to task 3e52283b's question).
//
// Two holds end with "carry on": the usage reserve (ReserveStop.CarryOnLine, "Told to carry on after the usage reserve")
// and the busy machine (BusyPause.CarryOnLine, "Told to carry on after the machine calmed down"). The line goes on the
// task the moment the hold is over and stays until the session works again (their ClearLine steps). In between, the
// carry-on is one of Deskbar's own messages, so CommentWaker holds it until the pace has a slot for it
// (ClaudeSessions.FreeSlotsForMessages), and that can take a long time for reasons that have nothing to do with the hold
// that ended: ten task sessions running against a cap of ten, the pace's own sum, a new usage hold, a busy machine.
//
// On 2026-12-05 the usage limit had come back and two tasks still sat under the Inbox's "Usage limit" section, "carries on
// when the usage allows", their line "Told to carry on after the usage reserve · no live session". The Inbox filed every
// reserve carry-on there by its opening words alone (InboxMarks.WaitsForLimit). Petre: "usage limit is lifted; if being
// held for other reasons, like 10 sessions already running, should say so".
//
// So, every poll, ClaudeSessions (NoteCarryOnWaits) writes what holds the carry-on after the line's own words, the same
// reason a queued resume's "Waits to resume: " line carries (ClaudeSessions.HeldBecause, UsagePace.QueuedReason):
//
//     Told to carry on after the usage reserve, waits: 10 task sessions are running, the most Deskbar runs at once
//
// and takes the suffix away again once nothing holds it (the message is going out, one at a time). The opening words are
// untouched, and every reader of the two lines matches them with StartsWith (the keeper, keep-warm, the carry-on memory,
// the usage log's waits, which key on the prefix so a changed reason writes no new "waits" line), so they all go on as
// before. The Inbox then files the task by the reason (HoldOf):
//
//   * a usage reason (UsagePace.IsUsageReason: a usage hold, the reserve, the week reserve, the pace's sum): the usage
//     limit's ceiling and section, as before, because the usage really does hold it again;
//   * the machine's reason ("machine busy"): the machine's chip and section;
//   * anything else, the cap's words or no suffix at all: "Waiting for a slot". With no suffix the carry-on is only in
//     CommentWaker's one-at-a-time line (a cold session is compacted first, about 40 s each, task 3e52283b), which is
//     waiting its turn too, and no longer a wait for the limit.
public enum CarryOnHold
{
    /// <summary>The usage holds the carry-on again: a usage hold, the reserve, the week reserve or the pace's own sum.</summary>
    Usage,

    /// <summary>The busy machine holds it.</summary>
    Machine,

    /// <summary>It waits its turn: the cap on running sessions, starts and resumes ahead of it, or the one-at-a-time line.</summary>
    Turn,
}

public static class CarryOnWait
{
    /// <summary>What stands between a carry-on line's own words and the reason that holds it now.</summary>
    public const string Joint = ", waits: ";

    // The two carry-on lines, the record each hold writes (see the header).
    static readonly IReadOnlyList<string> CarryOnLines = [ReserveStop.CarryOnLine, BusyPause.CarryOnLine];

    // The words a busy machine's reason starts with (UsagePace.QueuedReason's PaceMode.Busy).
    const string MachineReason = "machine busy";

    /// <summary>The carry-on line a status line opens with, or None when it is no carry-on.</summary>
    public static Maybe<string> CarryOnOf(string? line) =>
        CarryOnLines.TryFirst(carryOn => (line ?? "").StartsWith(carryOn, StringComparison.Ordinal));

    /// <summary>
    /// The line a carry-on should carry now: its own words, then the reason after <see cref="Joint"/> when something holds
    /// it, or the bare words when nothing does. None for a line that is no carry-on, which is never rewritten.
    /// </summary>
    public static Maybe<string> LineFor(string? line, Maybe<string> reason) =>
        CarryOnOf(line).Map(carryOn => carryOn + reason.Map(why => Joint + why).GetValueOrDefault(""));

    /// <summary>The reason written after a carry-on line's own words, or None when there is none (or no carry-on).</summary>
    public static Maybe<string> ReasonOf(string? line) =>
        CarryOnOf(line)
            .Map(carryOn => (line ?? "")[carryOn.Length..])
            .Where(rest => rest.StartsWith(Joint, StringComparison.Ordinal))
            .Map(rest => rest[Joint.Length..]);

    /// <summary>What holds a carry-on, by the reason on its line (see the header), or None when the line is no carry-on.</summary>
    public static Maybe<CarryOnHold> HoldOf(string? line) =>
        CarryOnOf(line).Map(_ => ReasonOf(line)
            .Map(why => UsagePace.IsUsageReason(why) ? CarryOnHold.Usage
                : why.StartsWith(MachineReason, StringComparison.Ordinal) ? CarryOnHold.Machine
                : CarryOnHold.Turn)
            .GetValueOrDefault(CarryOnHold.Turn));

    /// <summary>Whether a status line is a carry-on held by <paramref name="hold"/>.</summary>
    public static bool HeldBy(string? line, CarryOnHold hold) =>
        HoldOf(line).Map(held => held == hold).GetValueOrDefault(false);
}
