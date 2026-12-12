using Deskbar.Core.Control;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// Reading the Gemini CLI's `-o json` output (GeminiReply) and the call that produces it (GeminiCall). The success sample is
// real output from Gemini CLI 0.46.0 on the owner's PC (an 8 s English note, flash-lite), the failure shape is the CLI's
// documented `error` object. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the words come from".
public class GeminiReplyTests
{
    const string Real =
        "{\"response\":\"Make the quick find remember the last search.\",\"stats\":{\"models\":{\"gemini-3.1-flash-lite\":"
        + "{\"api\":{\"totalRequests\":1,\"totalErrors\":0,\"totalLatencyMs\":3311},\"tokens\":{\"input\":7446,\"candidates\":33,\"thoughts\":253}}}}}";

    [Fact]
    public void The_response_field_is_the_transcript()
    {
        Assert.Equal("Make the quick find remember the last search.", GeminiReply.Parse(Real).Value);
    }

    [Fact]
    public void A_georgian_response_comes_back_whole_and_trimmed()
    {
        Assert.Equal("გამარჯობა, როგორ ხარ?", GeminiReply.Parse("{\"response\":\"  გამარჯობა, როგორ ხარ?\\n\"}").Value);
    }

    [Fact]
    public void Pretty_printed_output_with_a_line_of_chatter_before_it_still_parses()
    {
        var stdout = "Loaded cached credentials.\r\n{\r\n  \"response\": \"Hello there.\",\r\n  \"stats\": {}\r\n}\r\n";

        Assert.Equal("Hello there.", GeminiReply.Parse(stdout).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("Ripgrep is not available. Falling back to GrepTool.")]
    [InlineData("{ not json")]
    [InlineData("[\"response\"]")]
    public void Output_that_is_not_a_json_object_fails(string stdout)
    {
        Assert.True(GeminiReply.Parse(stdout).IsFailure);
    }

    [Fact]
    public void An_error_object_fails_with_its_message()
    {
        var stdout = "{\"error\":{\"type\":\"FatalAuthenticationError\",\"message\":\"Please sign in again.\",\"code\":41}}";

        var parsed = GeminiReply.Parse(stdout);

        Assert.True(parsed.IsFailure);
        Assert.Equal("Please sign in again.", parsed.Error);
        Assert.Equal("Please sign in again.", GeminiReply.ErrorIn(stdout).Value);
    }

    [Fact]
    public void An_error_object_without_a_message_names_its_type()
    {
        Assert.Equal("QuotaExceeded", GeminiReply.ErrorIn("{\"error\":{\"type\":\"QuotaExceeded\"}}").Value);
    }

    [Theory]
    [InlineData("{\"stats\":{}}")]
    [InlineData("{\"response\":\"\"}")]
    [InlineData("{\"response\":\"   \"}")]
    [InlineData("{\"response\":null}")]
    public void A_missing_or_empty_response_fails(string stdout)
    {
        Assert.True(GeminiReply.Parse(stdout).IsFailure);
    }

    [Fact]
    public void A_success_holds_no_error()
    {
        Assert.True(GeminiReply.ErrorIn(Real).HasNoValue);
        Assert.True(GeminiReply.ErrorIn("not json").HasNoValue);
    }

    [Fact]
    public void The_call_is_flash_lite_read_only_json_with_the_note_attached()
    {
        Assert.Equal(["-m", "flash-lite", "-e", "none", "--approval-mode", "plan", "-o", "json", "-p", GeminiCall.Prompt], GeminiCall.Arguments);
        Assert.Contains("@note.wav", GeminiCall.Prompt);
        Assert.Contains("Georgian script", GeminiCall.Prompt);
        Assert.Equal(TimeSpan.FromSeconds(60), GeminiCall.Timeout);
    }

    [Fact]
    public void Through_cmd_the_prompt_stays_one_quoted_argument()
    {
        var line = CommandLineQuoting.ForCmdRun(@"C:\Users\x\AppData\Roaming\npm\gemini.cmd", GeminiCall.Arguments);

        Assert.StartsWith("/d /v:off /c \"\"C:\\Users\\x\\AppData\\Roaming\\npm\\gemini.cmd\" -m flash-lite", line);
        Assert.EndsWith($" -p \"{GeminiCall.Prompt}\"\"", line);
    }
}
