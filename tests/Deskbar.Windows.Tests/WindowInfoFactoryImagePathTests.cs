using Deskbar.Windows.Monitoring;

namespace Deskbar.Windows.Tests;

// The read that gives an elevated process's window a Bookmark item (Deskbar-reports #16: an app run as
// administrator had none), through ShellBookmarkSources.ExeOfProcess. An elevated process cannot be started from a test, so these pin
// the call itself on processes the test can see: it must answer the same path MainModule does, and
// answer null rather than throw for a process that is not there.
public sealed class WindowInfoFactoryImagePathTests
{
    [Fact]
    public void The_limited_handle_reads_the_same_path_the_module_list_does() =>
        Assert.Equal(Environment.ProcessPath, WindowInfoFactory.ImagePathOf(Environment.ProcessId), ignoreCase: true);

    [Fact]
    public void A_process_that_is_not_there_has_no_path() =>
        // No process id gets anywhere near this large (Windows hands them out from a small handle table).
        Assert.Null(WindowInfoFactory.ImagePathOf(int.MaxValue));
}
