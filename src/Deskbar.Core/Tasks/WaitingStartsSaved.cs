using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE FOLDER A WAITING START WAS ASKED FOR, KEPT ACROSS A RESTART (Deskbar task 6ea4e6fb, review of the branch).
//
// A start nobody clicked for waits in ClaudeSessions' queue, in memory, under its task's "Waits to start" line. Since task
// baf83d68 the line is the record a restart reads back (ClaudeSessions.RequeueStart), but the line names no folder, so a
// start came back only when its task had exactly one folder to start in (ClaudeTaskActions.Folders, which depends on the
// editor windows open at that moment). Every other start was dropped with "its folder is not known. Start it again."
//
// That was an edge case while waits were short. Task 6ea4e6fb made the usage reserve's No on an add box queue the task's
// start until the usage allows, which is hours (days for the week reserve), and Deskbar restarts with every release in
// between. The folder was the one Petre picked from the list, so dropping it undid his answer. So the queue's folders are
// kept in waiting-starts.json beside state.json, by task id, and RequeueStart prefers the saved one while it still exists.
//
// Pure apart from the file itself, as KeepWarmSaved is: a file missing or unreadable is no saved folders, never an error,
// since a start without one falls back to the old rule (one known folder, or dropped with a word in the thread).
public static class WaitingStartsSaved
{
    /// <summary>The file's name in Deskbar's state folder.</summary>
    public const string FileName = "waiting-starts.json";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The folders as JSON: the task id to the folder its waiting start was asked for.</summary>
    public static string ToJson(IReadOnlyDictionary<Guid, string> folders) => JsonSerializer.Serialize(folders, Json);

    /// <summary>The folders a file holds, or none for a file missing, unreadable or not this shape.</summary>
    public static IReadOnlyDictionary<Guid, string> Read(string path) =>
        Result.Try(() => File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<Guid, string>>(File.ReadAllText(path), Json) : null)
            .Map(saved => (IReadOnlyDictionary<Guid, string>)(saved ?? new Dictionary<Guid, string>()))
            .GetValueOrDefault(new Dictionary<Guid, string>());

    /// <summary>Writes the folders (through a temporary file, so a crash mid-write leaves the old one whole).</summary>
    public static Result Write(string path, IReadOnlyDictionary<Guid, string> folders) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, ToJson(folders));
            File.Move(temporary, path, overwrite: true);
        }, e => $"waiting starts not saved: {e.Message}");
}
