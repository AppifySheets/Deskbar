namespace Deskbar.Core.Tasks;

/// <summary>
/// The status line a session last wrote with `task status-line` (<see cref="TaskItem.SessionLine"/>), kept apart from
/// <see cref="TaskItem.StatusLine"/>, which Deskbar also writes while a start waits or runs on a server.
/// </summary>
/// <param name="Text">The line as the session wrote it.</param>
/// <param name="Carried">
/// Whether a session joined the task since the line was written, and has written none of its own yet: the line is what an
/// earlier run left behind, so it does not mean that the present session said anything (HostedStarts.Ended).
/// </param>
// Why it is kept (Deskbar-reports #203): a repeating task counted from its status line ("Last reminder <time>; 3 new PRs").
// Its next run was hosted on a server, and Deskbar wrote "Waits for <server> to start it.", "Starting on <server>…" and
// "Running on <server>." over that line in turn, so the run that read the line found its state gone. Deskbar's lines
// still show while the start is on its way, since they say why nothing runs yet, and the session's line comes back when
// its next session joins (TaskBoard.Join), which is before that session's first read of the task.
public sealed record SessionLine(string Text, bool Carried = false);
