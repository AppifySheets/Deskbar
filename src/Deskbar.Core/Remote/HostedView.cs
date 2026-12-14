using System.Globalization;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// WHAT A SERVER SHOWS OF THE SESSIONS IT RUNS FOR ANOTHER PC (Deskbar task ee0bf0c4; Petre, 2026-12-12: "that remote pc is
// a regular pc and i deserve to know what remote work deskbar is working on; show running tasks there, that were started
// from here"). The server is someone's ordinary desktop too, so its own Deskbar lists those sessions, read-only: the client
// owns each task, and nothing here can change it. Mockup https://claude.ai/artifact/SKH4evjdkdVKHEetG9RoEu, option B
// picked: one summary line on the bar ("2 sessions for DESKTOP-EUMPUNP · 1 working · 3.5 GB") that opens a section of
// the tasks panel, a row and a read-only page per session.
//
// Pure, so every rule is tested without a link or a process: the server's records (HostedBook, hosted.json), the client's
// copy of each task (the mirror, mirror.json, which the client sends whenever `task show` changes), the repo read from each
// worktree, and the memory of each session's process tree all arrive as values. RemoteHosting builds a view from them on
// every change and publishes it (RemoteHosting.Shown); the bar and the panel only draw it.

/// <summary>
/// One session this PC runs for the paired client, as its own Deskbar shows it. TaskId is the CLIENT's task. StatusLine is
/// the task's status line as the client last mirrored it, or its open question while it waits on the client's person;
/// empty when neither is known. Repo is "owner/repo" from the worktree's origin. MemoryBytes is the private memory of the
/// session's claude process and every process it started; none while unmeasured (no sample yet, or not running).
/// </summary>
public sealed record HostedLine(
    Guid TaskId, string Title, string StatusLine, string State, bool Busy, string? ShortId, string? SessionId,
    string Folder, string? Repo, long? MemoryBytes, string? Problem, DateTimeOffset Since)
{
    /// <summary>Whether the session runs now (its record says running).</summary>
    public bool Running => State == HostedState.Running;

    /// <summary>Whether a terminal can attach to it here: it runs and its short id is known (`claude attach &lt;short id&gt;`).</summary>
    public bool CanAttach => Running && !string.IsNullOrEmpty(ShortId);
}

/// <summary>
/// Everything this PC runs for the paired client. Client is that PC's machine name, as the link last heard it; none before
/// a client ever connected. Lines are newest first: running and starting sessions, then the ended and refused ones the
/// server keeps for a while (HostedBook.KeptFor: a week for an ended one, a day for a refused one).
/// </summary>
public sealed record HostedView(string? Client, ValueList<HostedLine> Lines)
{
    public static readonly HostedView Empty = new(null, []);

    /// <summary>The client's name for a caption: its machine name, or "another PC" while unknown.</summary>
    public string ClientName => string.IsNullOrWhiteSpace(Client) ? "another PC" : Client!;

    /// <summary>The sessions that are running or starting, the ones the bar's summary counts.</summary>
    public IReadOnlyList<HostedLine> Live => Lines.Where(l => l.State is HostedState.Running or HostedState.Starting).ToList();

    /// <summary>
    /// The bar's summary line (option B): "2 sessions for DESKTOP-EUMPUNP · 1 working · 3.5 GB". The working part only
    /// when one is, the memory only once something was measured. None when nothing is running or starting: the bar shows
    /// no line then, and ended sessions are only in the panel.
    /// </summary>
    public Maybe<string> Summary()
    {
        var live = Live;
        if (live.Count == 0) return Maybe<string>.None;
        var working = live.Count(l => l.Running && l.Busy);
        var measured = live.Where(l => l.MemoryBytes.HasValue).ToList();
        var parts = new List<string> { $"{live.Count} {(live.Count == 1 ? "session" : "sessions")} for {ClientName}" };
        if (working > 0) parts.Add($"{working} working");
        if (measured.Count > 0) parts.Add(HostedViews.Gb(measured.Sum(l => l.MemoryBytes!.Value)));
        return string.Join(" · ", parts);
    }
}

public static class HostedViews
{
    const double GiB = 1024d * 1024 * 1024;

    /// <summary>"3.5 GB", one decimal, always in GB (a session's tree is rarely under 0.1 GB, and the summary adds them).</summary>
    public static string Gb(long bytes) => (bytes / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    /// <summary>
    /// The view, from the server's records and what it knows of each. `mirrored` is the client's `task show` text of a task,
    /// `repoOf` the repo of a folder, `memory` the bytes under each session keyed by the first eight characters of its id,
    /// lower case (SessionMemory.ByShortId), which is a background session's short id.
    /// </summary>
    public static HostedView Of(
        string? client, HostedBook book, Func<Guid, Maybe<string>> mirrored, Func<string, Maybe<string>> repoOf,
        IReadOnlyDictionary<string, long> memory) =>
        new(client, book.Sessions
            .Select(s => new HostedLine(
                s.TaskId,
                s.Title,
                mirrored(s.TaskId).Bind(StatusLineIn).GetValueOrDefault(""),
                s.State,
                s.State == HostedState.Running && s.Busy,
                s.ShortId,
                s.SessionId,
                s.Folder,
                string.IsNullOrEmpty(s.Folder) ? null : repoOf(s.Folder).GetValueOrDefault(),
                s.State == HostedState.Running ? MemoryOf(s, memory) : null,
                s.Problem,
                s.Since))
            // Live first, then newest first within each part, so the panel's section reads top-down as the bar counts.
            .OrderBy(l => l.State is HostedState.Running or HostedState.Starting ? 0 : 1)
            .ThenByDescending(l => l.Since)
            .ToValueList());

    // The session's bytes by its short id, else by its full id's first eight characters (one key: the pty host names only
    // eight). None when no process of it was found in the sample.
    static long? MemoryOf(HostedSession s, IReadOnlyDictionary<string, long> memory) =>
        new[] { s.ShortId, s.SessionId }
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => SessionMemory.Key(id!))
            .Select(key => memory.TryGetValue(key, out var bytes) ? bytes : (long?)null)
            .FirstOrDefault(b => b.HasValue);

    /// <summary>
    /// What the line says after the title, from the client's `task show` JSON: its open question while it waits on the
    /// client's person (that is the news), else its status line. None when the text is not JSON or says neither.
    /// </summary>
    public static Maybe<string> StatusLineIn(string record)
    {
        try
        {
            using var doc = JsonDocument.Parse(record);
            string? Text(string name) =>
                doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } text
                    ? FirstLine(text)
                    : null;
            return (Text("question") is { } question ? $"Asks: {question}" : Text("statusLine")).AsMaybe();
        }
        catch (JsonException)
        {
            return Maybe<string>.None;
        }
    }

    // A question can run to paragraphs; the line takes its first.
    static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();
}
