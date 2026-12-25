using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A RESUME REFUSED AS UNTRUSTED TRUSTS ITS FOLDER AGAIN AND RETRIES ONCE (Deskbar task 528da72f). A session moved back to
// this PC from a server ("Restart on This PC") failed with "Workspace not trusted. Run `claude` in E:\repos\... once and
// accept the trust prompt, then retry.", said so twice in the thread, asked Petre to "open it to try again", and that
// failed the same way: nothing on the task could fix it. The same holds for the keeper's resume and a comment's wake,
// which all go through `claude --bg --resume` in the session's own folder.
//
// A resume runs in the folder the session already ran in on this PC (or, for a session that began on a server and came
// back, the repo's main checkout Petre pressed Restart on This PC for, which may never have been trusted here: that one is
// trusted on his decision below, not because it ran here). For a folder the session ran in, Claude Code trusted it once,
// so when it refuses now, the yes was most likely dropped by another session's save of .claude.json, the race measured in task c39f48cc,
// which the server already repairs for its own starts the same way (RemoteHosting: write the yes again, wait a moment,
// retry once). Petre decided on 2026-12-17 ("Trust and retry on any resume") that every resume does the same.
//
// RESUMES, AND STARTS IN DESKBAR'S OWN FOLDERS. A fresh start (`claude --bg` without --resume) keeps the rule in ClaudeTrust's
// header: Deskbar trusts a folder for a start only when the user picked it, and otherwise the start's own failure asks
// (TrustQuestion). So a start in any other folder passes through untouched. The exception is `own` (Deskbar-reports #200):
// the memory and usage investigators' folders, which Deskbar makes itself under its state folder, holding nothing. There is
// nothing of anyone's in them to distrust and nobody picks them, yet on every new PC the first investigation failed with
// "Workspace not trusted" and waited for someone to answer a prompt about a folder they had never heard of.
//
// The trust write is ClaudeTrustFile's in the app, which refuses a drive's root and the home folder: when it refuses or
// fails, nothing is retried and the first failure stands, with Claude's own words, as before. One retry only: a second
// refusal is a real one, and it goes to the caller unchanged.
public sealed class TrustRetryingCli(
    IClaudeCli inner,
    Func<string, Result> trust,
    Action<string>? trace = null,
    Func<TimeSpan, Task>? delay = null,
    Func<string, bool>? own = null) : IClaudeCli
{
    /// <summary>
    /// How long a call refused as untrusted waits after the yes is written before its one retry: long enough for a
    /// session's save that raced the write to have landed, short against a resume's launch (the server's value, task
    /// c39f48cc).
    /// </summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    readonly Func<TimeSpan, Task> wait = delay ?? Task.Delay;

    public async Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
    {
        var first = await inner.Run(arguments, workingDirectory, timeout).ConfigureAwait(false);
        if (first.IsSuccess || string.IsNullOrEmpty(workingDirectory)
            || !(IsResume(arguments) || own?.Invoke(workingDirectory) == true)
            || !ClaudeTrust.RefusedAsUntrusted(first.Error))
            return first;
        var folder = workingDirectory;
        var trusted = trust(folder);
        if (trusted.IsFailure)
        {
            trace?.Invoke($"claude cli: refused as untrusted in {folder}, and the yes could not be written again ({trusted.Error}); not retried");
            return first;
        }
        trace?.Invoke($"claude cli: refused as untrusted in {folder}; trusted it, retrying once");
        await wait(RetryDelay).ConfigureAwait(false);
        return await inner.Run(arguments, workingDirectory, timeout).ConfigureAwait(false);
    }

    /// <summary>Whether the call resumes a session: <c>--resume</c> among its arguments.</summary>
    public static bool IsResume(IReadOnlyList<string> arguments) => arguments.Contains("--resume");
}
