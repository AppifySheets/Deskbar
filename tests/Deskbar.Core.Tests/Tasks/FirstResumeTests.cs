using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Task 512f8981: the resume of a session Claude Code has no background job of on this machine.
public class FirstResumeTests
{
    static readonly DateTimeOffset At = new(2026, 12, 20, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_model_is_the_newest_calls() =>
        Assert.Equal(Maybe.From("claude-sonnet-5-5"), FirstResume.ModelOf(
        [
            ResumeCompactionTests.Call(At, 1_000, "claude-opus-5-5", "msg_1"),
            ResumeCompactionTests.Call(At, 1_000, "claude-sonnet-5-5", "msg_2"),
            "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"go\"}}",
        ]));

    // The wake that compacts a cold session resumes it right after, when no call has been made since the boundary.
    [Fact]
    public void A_compaction_does_not_hide_the_model() =>
        Assert.Equal(Maybe.From("claude-opus-5-5"), FirstResume.ModelOf(
            [ResumeCompactionTests.Call(At, 300_000), ResumeCompactionTests.BoundaryLine(At, 300_000, 20_000)]));

    [Fact]
    public void No_call_no_model() => Assert.True(FirstResume.ModelOf(["", "not json"]).HasNoValue);

    // --chrome, a message and a resume with neither all keep their places after the options.
    [Fact]
    public void The_options_go_after_bg_and_the_rest_stays_as_it_was()
    {
        Assert.Equal(["--bg", .. FirstResume.Options("sonnet"), "--resume", "s1"], FirstResume.WithOptions(["--bg", "--resume", "s1"], "sonnet"));
        Assert.Equal(["--bg", .. FirstResume.Options("sonnet"), "--chrome", "--resume", "s1", "hi"],
            FirstResume.WithOptions(["--bg", "--chrome", "--resume", "s1", "hi"], "sonnet"));
        Assert.Equal(["--bg", "--resume", "s1", "hi"], SessionMove.KnownJobResume(SessionMove.ResumeArguments("s1", "hi", "sonnet")).Value);
    }

    [Fact]
    public void The_job_file_is_under_the_sessions_short_id() =>
        Assert.Equal(Path.Combine("home", "jobs", "d7ae2772", "state.json"), FirstResume.JobFile("home", "d7ae2772-343a-464b-8972-b4f7b7b633ce"));
}
