using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// WHAT HostedStarts KEEPS ACROSS A RESTART (server-first placement PR 3, review finding 2), in hosted-starts.json beside
// waiting-starts.json. Its starts lived in memory only, so a restart lost every start that waited for a server, and a start
// already sent was forgotten while the server was still cloning it: pickup or a new start could then launch the task here
// as well. So two lists are kept:
//   Waiting  the starts not sent yet: the task, its folder, and whether it was his own click. At the next start they are
//            asked for again through ClaudeSessions.Start, as RequeueStart does for the local queue, and placed afresh.
//   Sent     the sends not answered yet: the task, the server, when it went. They hold the task for that server again
//            (HostedStarts' `sent` notes), until the session joins or the note lapses.
public sealed record SavedHostedStart(Guid TaskId, string Folder, bool Clicked);

public sealed record SavedHostedSend(Guid TaskId, Guid Server, DateTimeOffset At);

public sealed record HostedStartsSaved(IReadOnlyList<SavedHostedStart> Waiting, IReadOnlyList<SavedHostedSend> Sent)
{
    public const string FileName = "hosted-starts.json";

    public static HostedStartsSaved Empty { get; } = new([], []);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The saved starts, or none when the file is missing or unreadable (a lost list costs starts, never the app).</summary>
    public static HostedStartsSaved Read(string path) =>
        Result.Try(() => File.Exists(path) ? JsonSerializer.Deserialize<HostedStartsSaved>(File.ReadAllText(path), Json) : null)
            .Map(saved => saved is null ? Empty : new HostedStartsSaved(saved.Waiting ?? [], saved.Sent ?? []))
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
