using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The sort-out session's folder (design: docs/superpowers/specs/2026-12-12-intake-session-design.md). Like the manager,
// it lives under the state directory, so its sessions are told apart from the user's by folder alone.
public class SortOutSessionTests
{
    [Fact]
    public void FolderIn_is_sort_out_under_the_state_directory() =>
        Assert.Equal(Path.Combine(@"C:\state", "sort-out"), SortOutSession.FolderIn(@"C:\state"));

    [Theory]
    [InlineData(@"C:\state\sort-out")]
    [InlineData(@"c:\STATE\Sort-Out")]
    [InlineData(@"C:\state\sort-out\")]
    [InlineData("C:/state/sort-out/")]
    public void IsSortOutFolder_ignores_case_and_a_trailing_slash(string folder) =>
        Assert.True(SortOutSession.IsSortOutFolder(@"C:\state", folder));

    [Theory]
    [InlineData(@"C:\state\manager")]
    [InlineData(@"C:\state\sort-out2")]
    [InlineData(@"C:\state")]
    public void IsSortOutFolder_refuses_other_folders(string folder) =>
        Assert.False(SortOutSession.IsSortOutFolder(@"C:\state", folder));
}
