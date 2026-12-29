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
    public static Maybe<string> Conversation(string jobFolder) =>
        Result.Try(() =>
            {
                using var file = new FileStream(Path.Combine(jobFolder, "state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(file);
                return document.RootElement is { ValueKind: JsonValueKind.Object } root
                    && root.TryGetProperty("resumeSessionId", out var id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() is { Length: > 0 } conversation
                        ? conversation
                        : Maybe<string>.None;
            })
            .GetValueOrDefault(Maybe<string>.None);
}
