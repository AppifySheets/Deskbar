using System.Globalization;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// ONE PROGRAM OR ONE PROCESS, LOOKED AT CLOSELY: `memory processes <pid>|<name>` (Deskbar-reports #200).
//
// WHY IT EXISTS. The snapshot shows the twelve largest processes with their command lines cut short. To judge one of them
// the memory investigator wants more: what started it, what runs under it, the rest of its command line, the smaller
// copies of the same program. It asked Windows with a PowerShell process query, and its "don't ask" mode refused it. An
// allow rule for PowerShell (or wmic) cannot be kept to reading, since the same command line can also end a process or
// write a file. So Deskbar answers the question itself, over the same sample the snapshot is built from, and the
// session's commands stay the shim's own verbs.
//
// Pure, like MemorySnapshot: the process list, command lines, board and stop guard arrive as values or delegates.
public static class ProcessLook
{
    // Rows enough for a tree of build workers or every copy of a program, few enough that a look at "svchost" stays short.
    const int MaxRows = 30;

    // A claude's command line holds its whole first message, so a line is cut here too, well past the snapshot's 160.
    const int CommandLineLimit = 600;

    const int MaxParents = 16;

    /// <summary>
    /// The Markdown for <paramref name="query"/>: a number is a process id (the process, what started it, up to the first,
    /// and everything under it), anything else a program's name with or without ".exe" (every process of that name). The
    /// largest come first. A failure says that nothing matches.
    /// </summary>
    public static Result<string> Markdown(string query, IReadOnlyList<ProcessSample> processes, Func<int, Maybe<string>> commandLineOf,
        TaskBoard board, DateTimeOffset at, Func<int, Result> stoppable, Func<ProcessSample, Maybe<ClaudeSessionFile>>? sessionFileOf = null)
    {
        var byPid = processes.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First());

        string Row(ProcessSample p) =>
            $"| {p.ProcessId} | {p.ParentProcessId} | {MemorySnapshot.Cell(p.Name)} | {MemorySnapshot.Mb(p.PrivateBytes)} | {MemorySnapshot.Age(at, p.Started)} | "
            + $"{MemorySnapshot.Cell(MemorySnapshot.OwnerText(ProcessOwners.Of(p.ProcessId, byPid, commandLineOf, board, sessionFileOf)))} | "
            + $"{MemorySnapshot.Stop(stoppable(p.ProcessId))} | {MemorySnapshot.CommandLineCell(CommandLine(commandLineOf(p.ProcessId)))} |";

        // Only the rows shown are judged and have their command lines read: a name can match a hundred processes.
        string Table(string heading, IReadOnlyList<ProcessSample> rows) =>
            new StringBuilder()
                .AppendLine(heading)
                .AppendLine()
                .AppendLine("| Pid | Parent | Name | Private | Age | Owner | Stop | Command line |")
                .AppendLine("|---|---|---|---|---|---|---|---|")
                .AppendJoin("\n", rows.Take(MaxRows).Select(Row))
                .AppendLine()
                .Append(rows.Count > MaxRows ? $"\n{rows.Count - MaxRows} smaller ones are left out.\n" : "")
                .ToString();

        // 0 is Windows' Idle entry and stands for "no parent known" in the sample, so everything orphaned would sit under it.
        return int.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            ? pid != 0 && byPid.TryGetValue(pid, out var process)
                ? Of(process)
                : Result.Failure<string>($"no process has the id {pid} now")
            : Named(processes.Where(p => ProgramName(p.Name).Equals(ProgramName(query), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.PrivateBytes).ToArray());

        Result<string> Named(IReadOnlyList<ProcessSample> found) =>
            found.Count == 0
                ? Result.Failure<string>($"no process is called \"{query}\" now; the name is the program's, with or without .exe")
                : Table($"**{ProgramName(query)}.exe:** {found.Count} running, {MemorySnapshot.Mb(found.Sum(p => p.PrivateBytes))} private memory in all.", found);

        Result<string> Of(ProcessSample process)
        {
            var under = ProcessOwners.Tree(process.ProcessId, byPid).Skip(1).Select(id => byPid[id])
                .OrderByDescending(p => p.PrivateBytes).ToArray();
            var parents = Parents(process, byPid);
            return string.Join("\n",
                new[] { Table($"**{MemorySnapshot.Cell(process.Name)} (pid {process.ProcessId})**", [process]) }
                    .Concat(parents.Count > 0 ? [Table("**Started by**, the nearest first:", parents)] : ["What started it is no longer running.\n"])
                    .Concat(under.Length > 0
                        ? [Table($"**Under it:** {under.Length}, {MemorySnapshot.Mb(under.Sum(p => p.PrivateBytes))} private memory in all.", under)]
                        : ["Nothing runs under it.\n"]));
        }
    }

    // The process's parents, nearest first, until one is not known. A parent of 0 means just that (the sample gives it
    // for one that is gone), though the sample does hold a process 0, Windows' Idle. Bounded, and a loop (a
    // reused pid) ends it.
    static IReadOnlyList<ProcessSample> Parents(ProcessSample process, IReadOnlyDictionary<int, ProcessSample> byPid)
    {
        var chain = new List<ProcessSample>();
        var at = process;
        while (chain.Count < MaxParents && at.ParentProcessId != 0 && byPid.TryGetValue(at.ParentProcessId, out var parent)
            && parent.ProcessId != process.ProcessId && !chain.Contains(parent))
        {
            chain.Add(parent);
            at = parent;
        }
        return chain;
    }

    static string ProgramName(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    // Redacted BEFORE the cut, so a token that straddles it is not shown in part (ClaudeChat.RedactCommandLine): programs are often
    // started with keys on their command lines, and the answer lands in the session's transcript.
    static string CommandLine(Maybe<string> read)
    {
        var text = ClaudeChat.RedactCommandLine(read.GetValueOrDefault(""));
        return text.Length <= CommandLineLimit ? text : text[..CommandLineLimit] + "...";
    }
}
