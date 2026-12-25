using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tasks;

// "WORKING ON IT" THE MOMENT A SESSION IS ON THE TASK (Deskbar task 4d3c26c6).
//
// Petre, 2026-12-13: "at this stage i don't know if anything is working on this; give it an immediate working on it once
// you have sign that the session is on it". A task Deskbar started kept the line Deskbar wrote while it placed the start
// ("Started on this PC: no server had room.", "Waits to start: ...", "Waits for <server> to start it.") until the session
// got round to setting its own, which can take a minute or more of reading. Nothing in between said a session had it.
//
// The sign is the session's join (TaskBoard.Join): every road a session takes onto its task goes through it, the start's
// claim on the poll (ClaudeSessions), the SessionStart hook, the session's own `task join`, a move from another machine.
// So the first join of a session that is not already live on the task swaps a line of that kind for WorkingLine.Line.
//
// Only lines Deskbar wrote while a start waited, or no line at all, are replaced: a line a session set is its own last word
// (what it waits on, what is merged), and Deskbar's other lines (the limit stop, the busy pause, compacting) have their own
// owners that take them back. A task waiting on the user keeps its line, as Join keeps its status. A hosted session's join
// is followed at once by HostedStarts' "Running on <server>." line, which says the same with the machine in it.
//
// A line a session wrote before that start began comes back instead (TaskItem.SessionLine, Deskbar-reports #203): a
// repeating task's run may read where the last one stopped from it, and the waiting start's line had covered it.
//
// The reason a start stayed on this PC is kept in the new line ("Working on it on this PC: no server had room."), since
// it is the only place the user reads why the server did not take it.
public static class WorkingLine
{
    public const string Line = "Working on it.";

    // HostedStarts' lines for a start that stayed on this PC (HostedStarts.Take and Placed.Here).
    const string StartedHere = "Started on this PC";

    /// <summary>
    /// The line <paramref name="task"/> gets when session <paramref name="sessionId"/> joins it (the last session's own line
    /// when a waiting start's covered it, else the working line), or none to keep the line it has: a session already live on the task (a rejoin, the session's own `task join` after the claim), a task waiting on
    /// the user, or a line that is not a waiting start's.
    /// </summary>
    public static Maybe<string> OnJoin(TaskItem task, string sessionId) =>
        task.Status == TaskStatus.WaitingOnYou || task.Sessions.Any(s => s.Id == sessionId && s.IsLive)
            ? Maybe<string>.None
            : task.SessionLine is { HasValue: true } own && Covers(task.StatusLine ?? "", own.Value.Text) ? own.Value.Text
            : For(task.StatusLine ?? "");

    // Whether `line` is one Deskbar wrote over the session's `own` line while a start waited or a hosted run went on: a
    // waiting start's (For), one of HostedStarts' about the run on a server or its limit stop, or any "Waits for ..." of a
    // start waiting for a server ("Waits for a server: A is busy"). The session's own line may open with the same words.
    static bool Covers(string line, string own) =>
        line != own
        && (For(line).HasValue || HostedLimitResume.MayWriteOver(line) || line.StartsWith("Waits for ", StringComparison.Ordinal));

    /// <summary>
    /// Whether <paramref name="line"/> is one this class writes: still Deskbar's, so a later waiting line (a resume queued
    /// at the cap, ClaudeSessions.NoteQueuedResumes) may replace it as it would an empty one.
    /// </summary>
    public static bool Is(string line) =>
        line == Line || line == "Working on it on this PC." || line.StartsWith("Working on it on this PC: ", StringComparison.Ordinal);

    /// <summary>The working line that replaces <paramref name="line"/>, or none when it is not a waiting start's line.</summary>
    public static Maybe<string> For(string line) =>
        line.Trim() switch
        {
            "" => Line,
            // "Started on this PC: <why>." keeps its why; "Started on this PC, where it is now set to run." has none to keep.
            var started when started.StartsWith(StartedHere + ": ", StringComparison.Ordinal) =>
                $"Working on it on this PC: {started[(StartedHere.Length + 2)..]}",
            var started when started.StartsWith(StartedHere, StringComparison.Ordinal) => "Working on it on this PC.",
            var waits when waits.StartsWith(UsagePace.StartQueuedLine, StringComparison.Ordinal)
                || waits.StartsWith(UsagePace.ResumeQueuedLine, StringComparison.Ordinal)
                || waits.StartsWith("Waits for ", StringComparison.Ordinal)
                   && (waits.EndsWith(" to start it.", StringComparison.Ordinal) || waits.EndsWith(" to resume it.", StringComparison.Ordinal)) => Line,
            // Pickup's own lines ("waits for", "no one folder", Deskbar task 33dbf200): a session joining ends what they say.
            var pickup when TaskPickup.IsPickupLine(pickup) => Line,
            _ => Maybe<string>.None,
        };
}
