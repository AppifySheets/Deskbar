using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE CONVERSATION A BACKGROUND JOB RUNS, from the file Claude Code keeps per job, <claude home>/jobs/<short id>/state.json
// (Deskbar task a550456f). The folder is named after the job's first conversation for good, and sessionId in the file stays
// that one too; resumeSessionId follows a /clear to the new conversation (measured 2026-12-06 on 2.1.337, ManagerRecord.JobId,
// and seen again on 2026-12-29 on 2.1.358 in two cleared assistants).
public static class ClaudeJobFile
{
    /// <summary>The id of the conversation the job in <paramref name="jobFolder"/> runs now, or none when its file is not
    /// there, cannot be read or does not say.</summary>
    // Read shared, since Claude Code rewrites the file while the job runs; a half-written one says nothing.
    public static Maybe<string> Conversation(string jobFolder) => Text(jobFolder, "resumeSessionId");

    /// <summary>
    /// The full id of the job that runs <paramref name="conversation"/> under <paramref name="claudeHome"/>, when a /clear
    /// began the conversation there, so the job is not named after it (Deskbar task 5d29f42c); none when no job names it.
    /// </summary>
    // A resume must go by this id: it continues the cleared conversation with the job's saved options, while one by the
    // conversation's own id starts a second job without them (ManagerRecord.JobId; measured again 2026-12-29 on 2.1.358).
    // Newest file first, because a machine keeps a thousand of these and the one looked for was written lately.
    public static Maybe<string> JobOf(string claudeHome, string conversation) =>
        Result.Try(() => new DirectoryInfo(Path.Combine(claudeHome, "jobs")) is { Exists: true } jobs
                ? jobs.EnumerateDirectories()
                    .OrderByDescending(job => File.GetLastWriteTimeUtc(Path.Combine(job.FullName, "state.json")))
                    .TryFirst(job => Conversation(job.FullName) == conversation)
                    .Bind(job => Text(job.FullName, "sessionId"))
                : Maybe<string>.None)
            .GetValueOrDefault(Maybe<string>.None);

    static Maybe<string> Text(string jobFolder, string property) =>
        Result.Try(() =>
            {
                using var file = new FileStream(Path.Combine(jobFolder, "state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(file);
                return document.RootElement is { ValueKind: JsonValueKind.Object } root
                    && root.TryGetProperty(property, out var id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() is { Length: > 0 } text
                        ? text
                        : Maybe<string>.None;
            })
            .GetValueOrDefault(Maybe<string>.None);
}
