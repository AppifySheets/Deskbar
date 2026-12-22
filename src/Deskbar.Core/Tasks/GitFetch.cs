using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A FETCH THAT LOST A RACE IS RUN AGAIN (Deskbar task ab9a080b).
//
// Every worktree of a clone shares its origin/* refs, and several sessions, the worktree sweep and a hosted start may all
// fetch in one clone at once. git reads a ref when the fetch begins and writes it at the end only if it still holds what
// was read, so when two fetches bring the same new commit, the slower one exits 1 with
//   error: cannot lock ref 'refs/remotes/origin/main': is at a41c55d5... but expected b8236426...
// although the ref already is where it should be. IT-PC094 refused a start over it. Measured with four fetches at once in a
// scratch clone: three lost every time a new commit had arrived, and the next fetch succeeded. Two writes at the very same
// moment give the other form, "Unable to create '....lock': File exists.".
//
// Any other failure (offline, no access) is returned at once. A lock file left by a git that crashed never goes away by
// itself, so the tries are few and its message still reaches the caller.
public static class GitFetch
{
    const int Tries = 4;
    static readonly TimeSpan DefaultPause = TimeSpan.FromSeconds(1);

    /// <summary>Whether git failed because another git was writing the same refs, which a second run gets past.</summary>
    public static bool LostRace(string error) =>
        error.Contains("cannot lock ref", StringComparison.OrdinalIgnoreCase)
        || error.Contains(".lock': File exists", StringComparison.OrdinalIgnoreCase)
        // Windows refuses the read while another git replaces the file (one of 158 lost races, measured in review). Never
        // "Permission denied" alone: that is also how an ssh key without access reads.
        || (error.Contains("packed-refs", StringComparison.OrdinalIgnoreCase)
            && error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs <c>git fetch &lt;arguments&gt;</c> in <paramref name="folder"/>, again after a <paramref name="pause"/> (one
    /// second when not given) while it loses to another fetch, up to four runs. The last run's result is the answer.
    /// </summary>
    public static async Task<Result<string>> Fetch(this IGit git, string folder, TimeSpan timeout, IReadOnlyList<string> arguments,
        Action<string>? trace = null, TimeSpan? pause = null)
    {
        for (var run = 1; ; run++)
        {
            var fetched = await git.Run(folder, timeout, ["fetch", .. arguments]).ConfigureAwait(false);
            if (fetched.IsSuccess || run == Tries || !LostRace(fetched.Error)) return fetched;
            trace?.Invoke($"git fetch in {folder} lost to another git at the same refs, run {run} of {Tries}: {fetched.Error}");
            await Task.Delay(pause ?? DefaultPause).ConfigureAwait(false);
        }
    }
}
