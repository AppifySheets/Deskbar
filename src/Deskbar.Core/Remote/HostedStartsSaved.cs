using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// WHAT HostedStarts KEEPS ACROSS A RESTART (server-first placement PR 3, review finding 2 and the second review's 1 and 2),
// in hosted-starts.json beside waiting-starts.json. Its starts lived in memory only, so a restart lost every start that
// waited for a server, and a start already sent was forgotten while the server was still cloning it: pickup or a new start
// could then launch the task here as well. So three lists are kept:
//   Waiting  the starts not sent yet: the task, its folder, and whether it was his own click. After the next start, once
//            this PC's first list read has settled and the servers have reported, they are asked for again through
//            ClaudeSessions.Start and placed afresh.
//   Pinned   the starts sent to a server and not answered yet, whole: what was sent, to which server, when, whether the send
//            went through, and what was known of the server's older refusal. They come back pinned to that server, so
//            they are sent again until a row answers them, and a refusal places them again.
//   Sent     the notes of sends whose start has gone from the lists (it joined, or was dropped) but whose session has not
//            been seen yet: they hold the task for that server a few minutes more (HostedStarts' `sent`).
public sealed record SavedHostedStart(Guid TaskId, string Folder, bool Clicked);

public sealed record SavedHostedPinned(
    Guid TaskId,
    string Folder,
    bool Clicked,
    Guid Server,
    DateTimeOffset SentAt,
    bool Delivered,
    bool Starting,
    bool SawRows,
    DateTimeOffset? RefusedBefore,
    string Title,
    string? Relative,
    string Origin,
    string? Branch,
    IReadOnlyList<string> Arguments,
    string Briefing,
    string TaskRecord);

public sealed record SavedHostedSend(Guid TaskId, Guid Server, DateTimeOffset At);

public sealed record HostedStartsSaved(IReadOnlyList<SavedHostedStart> Waiting, IReadOnlyList<SavedHostedSend> Sent)
{
    public const string FileName = "hosted-starts.json";

    public IReadOnlyList<SavedHostedPinned> Pinned { get; init; } = [];

    public static HostedStartsSaved Empty { get; } = new([], []);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The saved starts, or none when the file is missing or unreadable (a lost list costs starts, never the app).</summary>
    public static HostedStartsSaved Read(string path) =>
        Result.Try(() => File.Exists(path) ? JsonSerializer.Deserialize<HostedStartsSaved>(File.ReadAllText(path), Json) : null)
            .Map(saved => saved is null ? Empty : new HostedStartsSaved(saved.Waiting ?? [], saved.Sent ?? []) { Pinned = saved.Pinned ?? [] })
            .GetValueOrDefault(Empty);

    /// <summary>Written through a temporary file, so a crash mid-write leaves the old list, never half a file.</summary>
    public Result Write(string path) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, ToJson());
            File.Move(temporary, path, overwrite: true);
        }, e => $"hosted starts not saved: {e.Message}");
}
