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

    public void Dispose() => Directory.Delete(job, true);
}
