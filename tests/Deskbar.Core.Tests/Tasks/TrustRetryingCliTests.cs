using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A resume Claude Code refuses as untrusted writes the folder's yes again and retries once (Deskbar task 528da72f); a start,
// any other failure, and a yes that cannot be written pass the first answer through.
public class TrustRetryingCliTests
{
    const string Folder = @"E:\repos\BackendAPITasks";
    const string Refusal = "claude exited with code 1. Workspace not trusted. Run `claude` in E:\\repos\\BackendAPITasks once and accept the trust prompt, then retry.";
    static readonly IReadOnlyList<string> Resume = ["--bg", "--resume", "e6cf0f48-90ea-43b8-a52c-dc395b6072a4"];
    static readonly IReadOnlyList<string> Start = ["--bg", "work on the task"];

    // Answers each call with the next of its answers (the last one repeating) and records the calls.
    sealed class ScriptedCli(params Result<string>[] answers) : IClaudeCli
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
        {
            Calls.Add(arguments);
            return Task.FromResult(answers[Math.Min(Calls.Count - 1, answers.Length - 1)]);
        }
    }

    static (TrustRetryingCli Cli, List<string> Trusted) Wrap(IClaudeCli inner, Result trustAnswer)
    {
        var trusted = new List<string>();
        return (new TrustRetryingCli(inner, folder => { trusted.Add(folder); return trustAnswer; }, delay: _ => Task.CompletedTask), trusted);
    }

    [Fact]
    public async Task A_resume_refused_as_untrusted_is_trusted_and_retried_once()
    {
        var inner = new ScriptedCli(Result.Failure<string>(Refusal), Result.Success("resumed"));
        var (cli, trusted) = Wrap(inner, Result.Success());

        var answer = await cli.Run(Resume, Folder, TimeSpan.FromSeconds(30));

        Assert.Equal("resumed", answer.Value);
        Assert.Equal([Folder], trusted);
        Assert.Equal(2, inner.Calls.Count);
    }

    [Fact]
    public async Task A_second_refusal_is_returned_without_a_third_try()
    {
        var inner = new ScriptedCli(Result.Failure<string>(Refusal));
        var (cli, _) = Wrap(inner, Result.Success());

        var answer = await cli.Run(Resume, Folder, TimeSpan.FromSeconds(30));

        Assert.Equal(Refusal, answer.Error);
        Assert.Equal(2, inner.Calls.Count);
    }

    [Fact]
    public async Task A_start_refused_as_untrusted_is_not_trusted_here()
    {
        var inner = new ScriptedCli(Result.Failure<string>(Refusal));
        var (cli, trusted) = Wrap(inner, Result.Success());

        var answer = await cli.Run(Start, Folder, TimeSpan.FromSeconds(30));

        Assert.True(answer.IsFailure);
        Assert.Empty(trusted);
        Assert.Single(inner.Calls);
    }

    [Fact]
    public async Task A_yes_that_cannot_be_written_leaves_the_first_refusal()
    {
        var inner = new ScriptedCli(Result.Failure<string>(Refusal), Result.Success("resumed"));
        var (cli, _) = Wrap(inner, Result.Failure("A drive's root is never trusted."));

        var answer = await cli.Run(Resume, Folder, TimeSpan.FromSeconds(30));

        Assert.Equal(Refusal, answer.Error);
        Assert.Single(inner.Calls);
    }

    [Fact]
    public async Task Any_other_failure_is_not_retried()
    {
        var inner = new ScriptedCli(Result.Failure<string>("claude exited with code 1. No conversation found."));
        var (cli, trusted) = Wrap(inner, Result.Success());

        await cli.Run(Resume, Folder, TimeSpan.FromSeconds(30));

        Assert.Empty(trusted);
        Assert.Single(inner.Calls);
    }
}
