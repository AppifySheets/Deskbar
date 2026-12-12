using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Voice notes' recordings in a task's markdown (TaskAudio; docs/superpowers/specs/2026-12-12-voice-notes-design.md). A
// kept recording is a line of its own, [Recording 0:14](task-audio/<task>/<stamp>.wav), relative to the state folder;
// these pin how such lines are told apart from text, written, named, stripped from what a session reads, and that nothing
// outside task-audio counts as one of ours.
public class TaskAudioTests
{
    static readonly Guid Task = Guid.Parse("d4ea6cbe-12ef-420c-8847-fa40c302ac48");

    [Fact]
    public void Split_takes_recording_lines_out_with_their_durations()
    {
        var parts = TaskAudio.Split("Fix the login page\n\n[Recording 0:14](task-audio/abc/1.wav)");

        Assert.Equal("Fix the login page", parts.Text);
        Assert.Equal([new TaskRecording("task-audio/abc/1.wav", TimeSpan.FromSeconds(14))], parts.Recordings);
    }

    [Fact]
    public void Split_reads_an_angle_bracketed_path_and_minutes()
    {
        var parts = TaskAudio.Split("[Recording 4:59](<task-audio/abc/1.wav>)");

        Assert.Equal("", parts.Text);
        Assert.Equal(TimeSpan.FromSeconds(299), Assert.Single(parts.Recordings).Duration);
    }

    [Fact]
    public void Split_leaves_markdown_without_recordings_exactly_as_given()
    {
        const string markdown = "Line one\r\nLine two\n\n";

        Assert.Equal(markdown, TaskAudio.Split(markdown).Text);
        Assert.Empty(TaskAudio.Split(markdown).Recordings);
    }

    [Theory]
    // Not ours: another folder, a climb out, a space, another extension, an image line, a link inside a sentence.
    [InlineData("[Recording 0:01](task-images/abc/1.wav)")]
    [InlineData("[Recording 0:01](task-audio/../secrets/1.wav)")]
    [InlineData("[Recording 0:01](task-audio/abc/my note.wav)")]
    [InlineData("[Recording 0:01](task-audio/abc/1.mp3)")]
    [InlineData("![Recording 0:01](task-audio/abc/1.wav)")]
    [InlineData("Listen to [Recording 0:01](task-audio/abc/1.wav) first")]
    [InlineData("[Recording 0:01](C:/Users/me/1.wav)")]
    public void Split_leaves_what_is_not_ours_as_text(string line)
    {
        var parts = TaskAudio.Split(line);

        Assert.Equal(line, parts.Text);
        Assert.Empty(parts.Recordings);
    }

    [Fact]
    public void A_label_without_a_clock_reads_as_no_duration()
    {
        Assert.Equal(TimeSpan.Zero, Assert.Single(TaskAudio.Split("[voice](task-audio/abc/1.wav)").Recordings).Duration);
    }

    [Fact]
    public void Strip_removes_recordings_and_keeps_pictures_and_text()
    {
        var markdown = "Words\n\n![image](task-images/abc/1.png)\n[Recording 0:03](task-audio/abc/1.wav)";

        Assert.Equal("Words\n\n![image](task-images/abc/1.png)", TaskAudio.Strip(markdown));
    }

    [Fact]
    public void Join_puts_the_lines_after_a_blank_line_and_split_reads_them_back()
    {
        var recordings = new[] { new TaskRecording("task-audio/abc/1.wav", TimeSpan.FromSeconds(14)), new TaskRecording("task-audio/abc/2.wav", TimeSpan.FromSeconds(65)) };

        var joined = TaskAudio.Join("Words\n", recordings);

        Assert.Equal("Words\n\n[Recording 0:14](task-audio/abc/1.wav)\n[Recording 1:05](task-audio/abc/2.wav)", joined);
        Assert.Equal(recordings, TaskAudio.Split(joined).Recordings);
        Assert.Equal("Words", TaskAudio.Split(joined).Text);
    }

    [Fact]
    public void Join_with_no_text_is_the_lines_alone_and_with_no_recordings_the_text_as_it_was()
    {
        Assert.Equal("[Recording 0:02](task-audio/abc/1.wav)", TaskAudio.Join("", [new TaskRecording("task-audio/abc/1.wav", TimeSpan.FromSeconds(2))]));
        Assert.Equal("Words\n", TaskAudio.Join("Words\n", []));
    }

    [Fact]
    public void Line_is_the_one_markdown_line_of_the_design()
    {
        Assert.Equal("[Recording 0:14](task-audio/x/1.wav)", TaskAudio.Line("task-audio/x/1.wav", TimeSpan.FromSeconds(14.9)));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(4.9, "0:04")]
    [InlineData(14, "0:14")]
    [InlineData(60, "1:00")]
    [InlineData(299.99, "4:59")]
    [InlineData(725, "12:05")]
    [InlineData(-3, "0:00")]
    public void ClockOf_is_minutes_and_two_digit_seconds_rounded_down(double seconds, string expected)
    {
        Assert.Equal(expected, TaskAudio.ClockOf(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData("task-audio/abc/20261212-050607-089.wav", true)]
    [InlineData("task-audio/abc/20261212-050607-089-1.WAV", true)]
    [InlineData("task-audio/./abc/1.wav", false)]
    [InlineData("task-audio/abc/../../1.wav", false)]
    [InlineData("task-audio\\abc\\1.wav", false)]
    [InlineData("task-images/abc/1.png", false)]
    [InlineData("", false)]
    public void IsOurs_is_narrow(string relative, bool ours)
    {
        Assert.Equal(ours, TaskAudio.IsOurs(relative));
    }

    [Fact]
    public void RelativeFor_names_by_the_universal_moment_and_the_index()
    {
        var at = new DateTimeOffset(2026, 12, 12, 9, 6, 7, 89, TimeSpan.FromHours(4));

        Assert.Equal($"task-audio/{Task}/20261212-050607-089.wav", TaskAudio.RelativeFor(Task, at, 0));
        Assert.Equal($"task-audio/{Task}/20261212-050607-089-2.wav", TaskAudio.RelativeFor(Task, at, 2));
        Assert.True(TaskAudio.IsOurs(TaskAudio.RelativeFor(Task, at, 2)));
    }

    [Fact]
    public void Resolve_makes_ours_absolute_and_refuses_the_rest()
    {
        var root = Path.Combine(Path.GetTempPath(), "deskbar-state");

        Assert.Equal(Path.Combine(root, "task-audio", "abc", "1.wav"), TaskAudio.Resolve("task-audio/abc/1.wav", root).Value);
        Assert.True(TaskAudio.Resolve("task-audio/../1.wav", root).HasNoValue);
    }
}
