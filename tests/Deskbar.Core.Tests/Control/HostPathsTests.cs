using Deskbar.Core.Control;

namespace Deskbar.Core.Tests.Control;

// The per-OS path rules (HostPaths; design docs/superpowers/specs/2026-12-12-linux-session-host-design.md, Paths). Pure
// string work, except SameFull, which resolves with Path.GetFullPath and so is tested with paths of the OS the tests run
// on. The Windows rules must answer exactly what FolderPath always answered: the Windows app's behaviour does not change.
public class HostPathsTests
{
    static readonly HostPaths Windows = HostPaths.Windows(p => p);
    static readonly HostPaths Posix = HostPaths.Posix;

    [Theory]
    [InlineData(@"C:\repos\x", @"c:/REPOS/x/")]
    [InlineData(@"C:\repos\x", "/c/repos/x")]
    [InlineData(@"C:\repos\x", "\"C:\\repos\\x\" ")]
    public void Windows_folders_are_the_same_in_any_case_and_form(string a, string b) => Assert.True(Windows.Same(a, b));

    [Fact]
    public void Windows_normalises_as_FolderPath_does() =>
        Assert.Equal(FolderPath.Normalise("c:/Repos/X/", p => p), Windows.Normalise("c:/Repos/X/"));

    [Fact]
    public void Windows_expands_a_short_name_through_its_long_path()
    {
        var paths = HostPaths.Windows(p => p.Replace("TASKSP~1", "TaskSpaces"));

        Assert.True(paths.Same(@"E:\repos\TASKSP~1", @"E:\repos\TaskSpaces"));
    }

    [Fact]
    public void Posix_folders_differing_in_case_are_two_folders() =>
        Assert.False(Posix.Same("/home/u/work/Repo", "/home/u/work/repo"));

    [Theory]
    [InlineData("/home/u/work/repo", "/home/u/work/repo/")]
    [InlineData("/home/u/work/repo", " \"/home/u/work/repo\" ")]
    public void Posix_folders_ignore_quotes_and_a_trailing_slash(string a, string b) => Assert.True(Posix.Same(a, b));

    [Theory]
    [InlineData("/", "/")]
    [InlineData("//", "/")]
    [InlineData("/home/u/", "/home/u")]
    [InlineData(@"/home/u/a\b", @"/home/u/a\b")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Posix_keeps_the_root_and_backslashes(string? raw, string expected) => Assert.Equal(expected, Posix.Normalise(raw));

    [Fact]
    public void The_comparers_follow_the_rule()
    {
        Assert.Equal(StringComparison.OrdinalIgnoreCase, Windows.Comparison);
        Assert.Equal(StringComparison.Ordinal, Posix.Comparison);
        Assert.Equal('/', Posix.Separator);
        Assert.Equal('\\', Windows.Separator);
    }

    [Fact]
    public void Current_is_the_rule_of_the_OS_the_tests_run_on() =>
        Assert.Equal(OperatingSystem.IsWindows() ? "windows" : "posix", HostPaths.Current(p => p).Name);

    [Fact]
    public void SameFull_resolves_dot_dot_and_a_trailing_separator()
    {
        var root = Path.GetTempPath();
        var paths = HostPaths.Current(p => p);

        Assert.True(paths.SameFull(Path.Combine(root, "a", "..", "b"), Path.Combine(root, "b") + Path.DirectorySeparatorChar));
    }
}
