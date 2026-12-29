using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// ClaudeJobFile: the conversation a background job's state.json names (Deskbar task a550456f).
public sealed class ClaudeJobFileTests : IDisposable
{
    readonly string job = Directory.CreateTempSubdirectory("deskbar-job-").FullName;

    [Theory]
    [InlineData("""{"sessionId":"first","resumeSessionId":"cleared"}""", "cleared")]
    [InlineData("""{"sessionId":"first"}""", null)]
    [InlineData("""{"resumeSessionId":null}""", null)]
    [InlineData("""{"resumeSessionId":"clea""", null)]
    [InlineData("[]", null)]
    public void The_conversation_is_resumeSessionId_or_none(string json, string? conversation)
    {
        File.WriteAllText(Path.Combine(job, "state.json"), json);

        Assert.Equal(conversation, ClaudeJobFile.Conversation(job).GetValueOrDefault());
    }

    [Fact]
    public void A_job_with_no_file_names_nothing() => Assert.True(ClaudeJobFile.Conversation(Path.Combine(job, "gone")).HasNoValue);

    // Deskbar task 5d29f42c: a resume of a cleared conversation goes by the job it runs in, whose full id the file keeps.
    [Fact]
    public void The_job_of_a_cleared_conversation_is_found_by_it()
    {
        void Job(string name, string json)
        {
            var folder = Directory.CreateDirectory(Path.Combine(job, "jobs", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "state.json"), json);
        }
        Job("aaaaaaaa", """{"sessionId":"aaaaaaaa-full","resumeSessionId":"cleared"}""");
        Job("bbbbbbbb", """{"sessionId":"bbbbbbbb-full","resumeSessionId":"bbbbbbbb-full"}""");
        Directory.CreateDirectory(Path.Combine(job, "jobs", "empty"));

        Assert.Equal("aaaaaaaa-full", ClaudeJobFile.JobOf(job, "cleared").Value);
        Assert.True(ClaudeJobFile.JobOf(job, "other").HasNoValue);
        Assert.True(ClaudeJobFile.JobOf(Path.Combine(job, "gone"), "cleared").HasNoValue);
    }

    public void Dispose() => Directory.Delete(job, true);
}
