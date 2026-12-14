using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// DOES THIS TASK NEED THE PC THAT KEEPS THE TASK LIST? (Deskbar task baf4e710, 2026-12-14). Petre: "let's have deskbar
// determine what tasks go on remote vs local; start a small session on local that will determine that", and he picked
// "a cheap check before each start" together with "a session on the server that finds it needs this PC moves itself".
//
// WHY. Placement (SessionPlacement) goes servers first under auto, and it only knew a pin (`--on`, Start on) or a repo's
// run-on word. Tasks whose work needs Petre's own PC went to the server anyway and stalled there on the first step that
// needed it: "no infisical on IT-PC094" (5dd23a01), "cannot reach production" (92342f8e), "scripts not on IT-PC094"
// (1b9377ff). Each one cost a start there, a stall, and his attention to move it.
//
// WHAT IT IS. Before an auto start of an unpinned task goes to a server, ONE `claude -p` call on this PC reads the task's
// title, description and the user's comments and answers "this_pc" or "anywhere" with a reason (Prompt, Parse). The same
// lean one-shot as the triage (TaskTriage.Arguments: no tools, no settings, no MCP servers, no transcript), on Haiku: the
// question is a narrow reading of the task's words, and both wrong answers are cheap. A wrong "this_pc" runs the task here,
// as every task ran before servers came; a wrong "anywhere" is caught by the session itself, which is told to move here
// when it hits the wall (ClaudeStart.OnServerLine, `task restart --on here --after-turn`).
//
// "this_pc" pins the task to this PC (TaskItem.StartOn = here), so later starts skip the call and the pin is visible and
// undoable in the task's "Start on" menu. "anywhere" changes nothing on the task; HostedStarts remembers it for the run.
// A failed call (no claude, a timeout, an answer that does not parse) decides nothing and the start is placed as before.
public static class PlacementCheck
{
    /// <summary>How long the call may take before it is given up and the start placed as before.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    // How much of the description and of the comments goes into the prompt: enough to see what the work touches.
    const int DescriptionLength = 1500;
    const int CommentsLength = 1500;

    /// <summary>
    /// The prompt: what this PC has that a server lacks, the servers by name and label, the task, and the JSON to answer in.
    /// <paramref name="workspace"/> is the task's workspace name ("" for none): a workspace is in practice one repository,
    /// and its name says what the work is about (an app with production data, or a desktop tool).
    /// </summary>
    public static string Prompt(TaskItem task, string workspace, string thisPc, IReadOnlyList<ServerLink> servers)
    {
        var description = Cut(TaskImages.Split(TaskAudio.Strip(task.Description)).Text, DescriptionLength);
        // The user's own words after the title: a comment written before the start often says what the task needs.
        var comments = Cut(string.Join(" / ", task.Comments.Where(c => c.SessionId.HasNoValue || c.ByManager).Select(c => c.Markdown)), CommentsLength);
        var serverLines = string.Join("\n", servers.Select(s =>
            $"- {SessionPlacement.NameOf(s)} (labels: {string.Join(", ", SessionPlacement.LabelsOf(s))})"));
        return
            "You decide where an AI coding session for a task should run. Answer with one JSON object and nothing else.\n\n"
            + $"THIS PC ({thisPc}) is the person's own work PC. Only it has: their secrets CLI (infisical) and credentials, "
            + "network access to production servers and production databases (VPN, internal addresses), their browser with its "
            + "sign-ins (Partner Center, admin portals, Google, banks), their screen and desktop apps they look at, local "
            + "databases, and files and scripts that live only there (outside git repositories).\n"
            + "THE SERVERS are other PCs. Each clones the task's repository from GitHub and has git, gh, dotnet, node and "
            + "Claude Code. They can build, test, write code, push branches and open pull requests. They have none of the "
            + "above, unless a label says so (a label names something the server has).\n"
            + serverLines + "\n\n"
            + "The task:\n"
            + (workspace.Length > 0 ? $"Workspace: {workspace}\n" : "")
            + $"Title: {Cut(task.Title, 400)}\n"
            + (description.Length > 0 ? $"Description: {description}\n" : "")
            + (comments.Length > 0 ? $"The person's comments: {comments}\n" : "")
            + "\nChoose one:\n"
            + "- \"this_pc\": the work clearly needs something only this PC has: reading production logs or data, running "
            + "something against production, using secrets, driving the person's browser or desktop, a file or script "
            + "outside the repository.\n"
            + "- \"anywhere\": code, docs, pull requests, reviews, research, questions; anything a fresh clone can do. "
            + "Choose this when unsure: a session that finds it needs this PC moves itself.\n\n"
            + "Answer exactly in this shape, with one short sentence the person will read:\n"
            + "{\"where\":\"this_pc|anywhere\",\"reason\":\"...\"}";
    }

    /// <summary>
    /// The call's arguments: the triage's lean one-shot (TaskTriage.Arguments, see its header for each flag) on Haiku.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string prompt, string sessionId) =>
        TaskTriage.Arguments(prompt, sessionId).Select(a => a == "sonnet" ? "haiku" : a).ToList();

    /// <summary>Reads the call's output: Claude Code's result document, and in its text the JSON object asked for.</summary>
    public static Result<PlacementNeed> Parse(string output) =>
        TaskTriage.ResultText(output).Bind(Answer);

    // The JSON object inside the model's text (it may wrap it in a code fence or a sentence despite being told not to).
    static Result<PlacementNeed> Answer(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return Result.Failure<PlacementNeed>($"no JSON object in the answer: {Cut(text, 200)}");
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            var where = root.TryGetProperty("where", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() ?? "" : "";
            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? Cut(r.GetString() ?? "", 300) : "";
            return where.Trim().ToLowerInvariant() switch
            {
                "this_pc" => Result.Success(new PlacementNeed(true, reason)),
                "anywhere" => Result.Success(new PlacementNeed(false, reason)),
                _ => Result.Failure<PlacementNeed>($"an answer that is neither this_pc nor anywhere: {Cut(text, 200)}"),
            };
        }
        catch (JsonException e)
        {
            return Result.Failure<PlacementNeed>($"the answer is not JSON: {e.Message}");
        }
    }

    static string Cut(string text, int limit) =>
        text.ReplaceLineEndings(" ").Trim() is var line && line.Length > limit ? line[..(limit - 1)].TrimEnd() + "…" : line;
}

/// <summary>
/// The check's answer: whether the task needs this PC (<paramref name="ThisPc"/>), and the one sentence why, for the
/// task's thread and the trace.
/// </summary>
public sealed record PlacementNeed(bool ThisPc, string Reason);
