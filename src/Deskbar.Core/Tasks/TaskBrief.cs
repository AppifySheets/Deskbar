namespace Deskbar.Core.Tasks;

/// <summary>
/// A task's "Context and decisions" text, written by the task's own session with `task brief` (spec
/// `docs/superpowers/specs/2026-12-10-task-issue-design.md`). It is a short, current summary that is replaced as a whole
/// each time, never a log; a later step renders it into the task's own GitHub issue so colleagues and other sessions
/// can pick the work up. At is when it was last set.
/// </summary>
public sealed record TaskBrief(string Text, DateTimeOffset At)
{
    /// <summary>The longest brief accepted, in characters (the issue body has to hold it with the rest of the page).</summary>
    public const int MaxLength = 4000;
}
