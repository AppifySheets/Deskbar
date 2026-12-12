using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// HOW MUCH MEMORY EACH CLAUDE SESSION HOLDS, counted as Petre asked for the server's list of hosted sessions (Deskbar task
// ee0bf0c4, 2026-12-13: "claude plus the processes it started"): the session's claude processes and every process under
// them, dotnet, node, python (Serena) and the shells between, by private bytes.
//
// Each process counts once, for the NEAREST claude above it that names a session (ProcessOwners.Of, the memory
// investigator's owner walk, which goes through shells and interpreters because an MCP server's tree runs under them). The
// pty host and the session under it name one session, the host by its first eight characters and the session by its full
// id, so the key is the first eight characters, lower case: a background session's short id.
//
// Pure: the processes and the command-line reader arrive as values, so it is tested with fakes. The App reads the
// processes (ProcessMemory.Sample) off the UI thread.
public static class SessionMemory
{
    /// <summary>The key a session's bytes are kept under: the first eight characters of its id or short id, lower case.</summary>
    public static string Key(string sessionOrShortId) =>
        sessionOrShortId.Trim().ToLowerInvariant()[..Math.Min(8, sessionOrShortId.Trim().Length)];

    /// <summary>The private bytes under each Claude session in the sample, keyed by Key.</summary>
    public static IReadOnlyDictionary<string, long> ByShortId(IReadOnlyList<ProcessSample> processes, Func<int, Maybe<string>> readCommandLine)
    {
        // One command-line read per process per sample, whatever the number of walks through it (as MemorySnapshots.Build).
        var cache = new Dictionary<int, Maybe<string>>();
        Maybe<string> commandLineOf(int pid) => cache.TryGetValue(pid, out var cached) ? cached : cache[pid] = readCommandLine(pid);

        var byPid = processes.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First());
        return processes
            .Select(p => (p.PrivateBytes, Owner: ProcessOwners.Of(p.ProcessId, byPid, commandLineOf, TaskBoard.Empty)))
            .Where(x => x.Owner.HasValue)
            .GroupBy(x => Key(x.Owner.Value.SessionId))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.PrivateBytes));
    }
}
