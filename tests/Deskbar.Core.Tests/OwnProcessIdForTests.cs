using System.Runtime.CompilerServices;

namespace Deskbar.Core.Tests;

// Every WorkspaceManager these tests build without `ownProcessId` treats -1 as Deskbar's own pid, never the test
// host's. The fakes give their windows made-up pids, and with the real pid as the default a fake window whose pid
// matched the test host's was taken for Deskbar's own and not placed: a flake that only showed when CI's test host
// drew that pid (5000, twice). No process has pid -1, and no fake window uses it. See
// WorkspaceManager.DefaultOwnProcessId.
static class OwnProcessIdForTests
{
    // A module initializer runs once, when the assembly loads, before xunit runs any test, so no test can build a
    // manager before it is set, and nothing changes it afterwards. CA2255 warns against module initializers in
    // libraries; this is a test assembly that nothing else loads.
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void NeverTheTestHost() => WorkspaceManager.DefaultOwnProcessId = -1;
#pragma warning restore CA2255
}
