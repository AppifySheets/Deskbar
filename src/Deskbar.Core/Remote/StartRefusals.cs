using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// A START A SERVER REFUSED IS FILED AS A DESKBAR TASK (Deskbar task b98773f1). Petre, 2026-12-14: "if a task can't be
// started on a remote computer, file a deskbar task and start on the local pc". HostedStarts starts the refused task on
// this PC (or the next server with room) at once; the task written from here asks for the refusal's cause to be found and
// fixed, so the fallback does not quietly hide a server that keeps saying no.
//
// ONE OPEN TASK PER CAUSE. The key is the server's name and its words, with what differs from one start to the next taken
// out (ids, the 8-character task suffix of a worktree, numbers), so ten starts refused for one reason make one task with a
// line per start, not ten tasks. The key sits in the filed task's description on a line of its own, which is how a later
// refusal finds the task; once that task is closed, the next refusal files a new one (the cause came back).
//
// "NOT NOW" IS NOT "CAN'T" (review finding 2). A server that is busy or at its session cap says the start "is tried again
// later" (HostedRefusal), and one whose Deskbar restarted mid-start says so (HostedBook.Restarted): the client's re-send
// starts those. They keep the old way, skipped for two minutes and placed again, and file nothing: there is no cause to fix.
//
// Pure text and a board lookup; HostedStarts does the filing and assigning.
/// <summary>
/// What the server refused: a start sent to it, a restart there (resuming a session moved to it), or letting a session
/// it runs go to this PC ("Restart on" this PC, Deskbar-reports #104).
/// </summary>
public enum RefusedAct { Start, Resume, Leave }

public static class StartRefusals
{
    /// <summary>The line in a filed task's description that names its cause (see the header).</summary>
    public const string KeyPrefix = "Refusal key: ";

    // GUIDs, then any run of 7 or more hex digits that holds a digit and stands apart from other letters and digits (a task
    // suffix, also after "_"; a short or long commit), then plain numbers.
    static readonly Regex Varying = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|(?<![0-9a-zA-Z])(?=[0-9a-fA-F]*\d)[0-9a-fA-F]{7,}(?![0-9a-zA-Z])|\d+",
        RegexOptions.CultureInvariant);

    static readonly Regex Space = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>
    /// The cause of a refusal: the machine and the server's words, on one line, with the parts that vary per start as #.
    /// "IT-PC094: D:\repos\x\.claude\worktrees\remote-main-1ad6d8b4 is in use" and the same for another task give one key.
    /// </summary>
    public static string KeyOf(string machine, string problem)
    {
        var words = Space.Replace(Varying.Replace(problem ?? "", "#"), " ").Trim();
        var key = $"{machine.Trim()}: {(words.Length > 0 ? words : "no reason given")}";
        // Trimmed after the cut (review finding 1): the description is stored trimmed, so a key ending in a space would
        // never be found again and every refusal would file anew.
        return key.Length > 240 ? key[..240].TrimEnd() : key;
    }

    /// <summary>
    /// Whether the server means "not now" (see the header): busy or at its cap ("the start is tried again later"), or its
    /// Deskbar restarted during the start. Such a refusal is retried as before and not filed.
    /// </summary>
    public static bool NotNow(string? problem) =>
        problem is { } p && (p.TrimEnd().EndsWith("the start is tried again later.", StringComparison.OrdinalIgnoreCase)
                             || p.Trim().Equals("Deskbar restarted on the server during the start.", StringComparison.OrdinalIgnoreCase));

    /// <summary>The note on the refused task that names the filed one.</summary>
    public static string Filed(string machine, Guid filedId, RefusedAct act = RefusedAct.Start) =>
        $"{machine} {(act == RefusedAct.Leave ? "would not let this task's session go" : "refused to start this task")}; " +
        $"Deskbar filed it as task {Short(filedId)} for the cause to be fixed.";

    /// <summary>The filed task's title.</summary>
    public static string Title(string machine, RefusedAct act = RefusedAct.Start) =>
        act == RefusedAct.Leave ? $"{machine} would not let a session go" : $"{machine} refused to start a task";

    /// <summary>
    /// The filed task's description: what was refused, the server's own words, what Deskbar did instead, and what is asked.
    /// The key line comes last so a person reads the story first.
    /// </summary>
    public static string Description(string machine, string problem, Guid taskId, string taskTitle, RefusedAct act, string key) =>
        $"Deskbar task {Short(taskId)} \"{taskTitle}\" was refused by {machine} when {act switch
        {
            RefusedAct.Resume => "its session was to resume there",
            RefusedAct.Leave => $"its session was to leave {machine} for this PC",
            _ => "it was sent there to start",
        }}.\n\n"
        + $"{machine} said: {Said(problem)}\n\n"
        + act switch
        {
            RefusedAct.Resume => "Deskbar gave the restart up at once and put the session back where it ran before, so it carries on there.\n\n",
            RefusedAct.Leave => $"Deskbar ended the session on {machine} and brought it to this PC anyway. What it refused over stays in the session's folder on {machine}.\n\n",
            _ => "Deskbar started it on this PC instead (or on another server with room), so the work did not wait.\n\n",
        }
        + $"Find out why {machine} refused it and fix the cause, in Deskbar if it is a Deskbar fault, or say what has to change on {machine}. "
        + "Each further start refused for the same reason is added below as a comment.\n\n"
        + KeyPrefix + key;

    /// <summary>The comment a further refusal with the same cause adds to the filed task.</summary>
    public static string Again(string machine, string problem, Guid taskId, string taskTitle, RefusedAct act) =>
        $"{machine} refused Deskbar task {Short(taskId)} \"{taskTitle}\" too{act switch
        {
            RefusedAct.Resume => " (a restart there)",
            RefusedAct.Leave => " (a restart on this PC)",
            _ => "",
        }}: {Said(problem)}";

    /// <summary>The open task already filed for this cause, if any (see the header).</summary>
    public static Maybe<TaskItem> OpenFor(TaskBoard board, string key) =>
        board.Tasks.TryFirst(t => t.IsOpen && t.Description.Split('\n').Any(line => line.Trim() == KeyPrefix + key));

    static string Said(string problem) => string.IsNullOrWhiteSpace(problem) ? "nothing (no reason was given)." : problem.Trim();

    static string Short(Guid id) => id.ToString()[..8];
}
