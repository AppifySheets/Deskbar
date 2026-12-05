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

    // Stops processId and everything under it. `tree` is the pids MemoryStop judged stoppable, and processId must be in
    // it (it is the root). Fails, and kills nothing, when the process now started at a different time than
    // `expectedStart`: the pid was reused since the snapshot and the process now there is not the one that was judged.
    Result Stop(IReadOnlyList<int> tree, int processId, DateTimeOffset? expectedStart);
}
