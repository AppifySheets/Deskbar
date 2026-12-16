using CSharpFunctionalExtensions;

namespace Deskbar.App;

// WHAT DESKBAR IS DOING TO A SESSION THAT IS NOT RUNNING YET (Deskbar task 05ff383d; Petre, over a thread that said "the
// session's conversation is 315K tokens and has gone cold, so it is compacted before it reads this": "working chip is
// invisible and it should be, user should know something's being done").
// The chat's working line (ChatProgressPanel) shows only for a LIVE session whose transcript has a turn under way. While
// Deskbar compacts a big cold conversation (`claude -p --resume <id> /compact`, 20 seconds to a few minutes) and then
// resumes it, the session is not live, so for that whole stretch the page showed nothing at work. ClaudeSessions knows the
// stretch (the compaction, and the wake around it), and hands it on as this: the words the working line says after
// "Working", and when the step began, for its clock (none when the start is not known, then the line has no clock).
public sealed record ClaudeWakeStep(string Words, Maybe<DateTimeOffset> Since)
{
    /// <summary>The words while the conversation is compacted before its resume (ClaudeSessions.CompactBeforeWake).</summary>
    public const string CompactingWords = "compacting the conversation before resuming";

    /// <summary>The words while Deskbar wakes the session otherwise: the resume itself, until the session runs.</summary>
    public const string WakingWords = "waking the session";

    /// <summary>
    /// The server a hosted session is at work on while this PC's copy of its transcript shows no turn yet (Deskbar task
    /// ec5f971a); None for Deskbar's own wake steps above. Petre answered a hosted task's question and the page's session
    /// line said "Working" at once (the server's rows, HostedStarts.Busy), while the foot of the chat showed nothing: the
    /// transcript reaches this PC later than the server's word, and the working line went by the transcript alone. A step
    /// with a server shows even for a live session, and gives way as soon as the transcript has the turn
    /// (ChatProgressPanel.Show). The words are "on" and the server's name, set by the board (TasksBoard, MachineName).
    /// </summary>
    public Maybe<Guid> Server { get; init; }
}
