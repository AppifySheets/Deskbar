using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Abstractions;

// The OS half of the memory investigator (spec 2026-12-05-memory-investigator-design.md, sections 2 and 4): read every
// process's private memory, and stop one tree. Behind an interface so everything that decides WHAT to stop (MemorySnapshot,
// MemoryStop) is tested with fakes and never touches a real process.
public interface IProcessMemory
{
    // Every process on the machine with its private bytes, parent, start time and whether it owns a visible top-level
    // window. A process that cannot be read still appears (name and bytes), with no parent and no start time.
    IReadOnlyList<ProcessSample> Sample();

    // The process's command line, or None when it cannot be read (gone, elevated, protected).
    Maybe<string> CommandLineOf(int processId);

    // The text of the session file Claude Code keeps for a claude process, or None when there is none or it cannot be read.
    // Whether it is about that very process is for ClaudeSessionFile.For to say.
    Maybe<string> SessionFileOf(int processId);

    // Ends exactly the processes in `judged` (the StopPlan's tree as samples, each with its Started) and no others; processId
    // must be one of them, the root. Refuses, killing nothing, when a member has no start time or when a live process now
    // sits under the root that was not judged. Each member is ended only if its start time still matches its sample (a
    // reused pid is skipped). The text says what was stopped and what was skipped; "stopped partly" when both.
    Result<string> Stop(IReadOnlyList<ProcessSample> judged, int processId);
}
