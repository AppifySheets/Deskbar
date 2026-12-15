using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Control;

// WHAT HOLDS THE CONTROL PIPE, for a client that finds it busy (Deskbar-reports #110, #111).
//
// A client that waited 10 s for the pipe used to say only "another command held it, or Deskbar is stuck", and on a paired
// server that was all anyone learnt from five minutes of it. The pipe itself cannot be asked (that is the trouble), so the
// server keeps a short note beside it: what its one instance is doing now, since when, and for which command line. It is
// written on every turn of the pipe's loop (ControlPipeServer), into a small named shared-memory block rather than a file,
// because a write there costs nothing next to the request, needs no thread of its own and touches no disk, so it is
// current even when the thread pool or the UI thread is what stalls. The busy client reads it (ControlClient) and says it.
//
// The note is "<stage>\t<since, ms since 1970>\t<server pid>\t<command>", the command as ControlArguments.ForTrace
// writes it, so a hook's JSON and a task's free text never appear in it. Stage Idle means the instance is waiting for a
// client: a client that still finds the pipe busy then is told the loop itself is stuck, which is its own finding.
//
// Diagnostic only. Nothing decides on it, and a client prints it as text, cut short, whoever wrote it.
public static class PipeHolder
{
    public enum Stage { Idle, Reading, Running, Replying }

    public sealed record Note(Stage Stage, DateTimeOffset Since, int ProcessId, string Command);

    // The shared-memory block's size. A note longer than this, less its terminator, is cut.
    public const int Size = 1024;

    // The block's name for a pipe: per signed-in session already, since the pipe's name carries the session id.
    public static string MapName(string pipeName) => $"{pipeName}.holder";

    public static string Encode(Note note) =>
        string.Join('\t', note.Stage, note.Since.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            note.ProcessId.ToString(CultureInfo.InvariantCulture), Clean(note.Command));

    public static Maybe<Note> Decode(string text)
    {
        var parts = text.Split('\t', 4);
        return parts.Length == 4
            && Enum.TryParse<Stage>(parts[0], out var stage)
            && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
            ? new Note(stage, DateTimeOffset.FromUnixTimeMilliseconds(ms), pid, Clean(parts[3]))
            : Maybe<Note>.None;
    }

    // The sentence a busy client adds after "stayed busy for 10 seconds": what the server says holds the pipe. Times are the
    // client's local clock, which on one machine is the server's too.
    public static string Describe(Note note, DateTimeOffset now)
    {
        var since = $"{note.Since.ToLocalTime():HH:mm:ss} ({Age(now - note.Since)})";
        return note.Stage switch
        {
            Stage.Idle => $"No command holds it: Deskbar's pipe has been waiting for a client since {since}, so its control loop is stuck.",
            Stage.Reading => $"A client connected at {since} and has not sent its command yet.",
            Stage.Running => $"`{note.Command}` has held it since {since}, waiting for Deskbar to run it.",
            _ => $"`{note.Command}` has held it since {since}, writing its reply.",
        };
    }

    static string Age(TimeSpan age) =>
        age < TimeSpan.FromSeconds(1) ? "just now"
        : age < TimeSpan.FromMinutes(1) ? $"{age.TotalSeconds:0} s ago"
        : $"{(int)age.TotalMinutes} min {age.Seconds} s ago";

    // One line, no tabs, no control characters, and short: the note is read by another process and printed.
    static string Clean(string command)
    {
        var flat = new string(command.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return flat.Length > 200 ? flat[..200] + "…" : flat;
    }
}
