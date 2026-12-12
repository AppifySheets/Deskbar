using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A link to a file on this machine (FileLink; task f9f25172, "when giving file links, they should be clickable too").
// The text holding the link may come from a session, so the tests are mostly about what a click must NOT do: start a
// program, or reach out to a share.
[Trait("Category", "WindowsOnly")]
public class FileLinkTests
{
    static readonly IReadOnlySet<string> Files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        @"C:\work\design\index.html", @"C:\work\shot.PNG", @"C:\work\setup.exe", @"C:\work\run.ps1", @"C:\work\report.docx",
        @"C:\work\page.html.lnk", @"C:\work\notes",
    };

    static readonly IReadOnlySet<string> Folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        @"C:\", @"C:\work", @"C:\work\design",
    };

    static (FileLinkAction Action, string Path) Plan(string path) => FileLink.Plan(path, Files.Contains, Folders.Contains);

    [Theory]
    [InlineData("file:///C:/work/design/index.html", @"C:\work\design\index.html")]
    [InlineData(@"C:\work\design\index.html", @"C:\work\design\index.html")]
    [InlineData("C:/work/design/index.html", @"C:\work\design\index.html")]
    [InlineData("file:///C:/My%20Files/a.html", @"C:\My Files\a.html")]
    public void A_path_on_a_drive_is_local(string address, string path) =>
        Assert.Equal(path, FileLink.LocalPath(new Uri(address)).GetValueOrDefault());

    // Task 3cb8e4e6: a backticked span that is nothing but a path on a drive is a file link.
    [Theory]
    [InlineData(@"C:\Users\me\dev\start-x.cmd", @"C:\Users\me\dev\start-x.cmd")]
    [InlineData("C:/Users/me/dev/start-x.cmd", @"C:\Users\me\dev\start-x.cmd")]
    [InlineData(@"C:\Program Files\x\a.exe", @"C:\Program Files\x\a.exe")]
    [InlineData(@"  C:\work\design  ", @"C:\work\design")]
    [InlineData(@"C:\work\", @"C:\work\")]
    [InlineData(@"d:\work\notes.txt", @"d:\work\notes.txt")]
    [InlineData(@"C:\a-b\c d-e\f.cmd", @"C:\a-b\c d-e\f.cmd")]
    // Written as a DOS path, so a "%20" or a "#" in it is the file's own name, not an escape or a fragment.
    [InlineData(@"C:\work\a%20b#c.html", @"C:\work\a%20b#c.html")]
    public void A_path_written_as_code_is_a_path(string text, string path) =>
        Assert.Equal(path, FileLink.PathWritten(text).GetValueOrDefault());

    // Anything in doubt stays code: a command with switches, a bare drive, a path that is not on a drive of this machine
    // or that is not written in full, a share, a second colon, a quote, and a prose or a word.
    [Theory]
    [InlineData(@"C:\tools\x.exe --help")]
    [InlineData(@"C:\x.cmd /s")]
    [InlineData(@"C:\x.cmd -v")]
    [InlineData(@"C:\tools\npm.cmd install")]
    [InlineData(@"C:\Program Files\x\git.exe status")]
    [InlineData(@"C:\")]
    [InlineData("C:")]
    [InlineData("C:/")]
    [InlineData("start-x.cmd")]
    [InlineData(@"dev\start-x.cmd")]
    [InlineData(@".\start-x.cmd")]
    [InlineData(@"%APPDATA%\Deskbar\x.cmd")]
    [InlineData(@"~\dev\x.cmd")]
    [InlineData("/c/Users/me/x.cmd")]
    [InlineData(@"\\server\share\a.cmd")]
    [InlineData("//server/share/a.cmd")]
    [InlineData("file:///C:/work/a.html")]
    [InlineData("https://example.com/a.html")]
    [InlineData(@"C:\a.html:run.exe")]
    [InlineData(@"C:\work\a""b.html")]
    [InlineData(@"C:\work\a|b.html")]
    [InlineData(@"C:\work\a*.html")]
    [InlineData(@"C:\work\a?.html")]
    [InlineData(@"C:\work\..\a.html")]
    [InlineData("! C:\\x\\a.cmd")]
    [InlineData("dotnet build")]
    [InlineData("")]
    [InlineData("   ")]
    public void Anything_else_written_as_code_is_not_a_path(string text) =>
        Assert.True(FileLink.PathWritten(text).HasNoValue);

    // A share signs Windows in to its server; a second colon names a stream inside a file; a quote would end the
    // argument Explorer is given.
    [Theory]
    [InlineData("https://example.com/a.html")]
    [InlineData("file://server/share/a.html")]
    [InlineData(@"\\server\share\a.html")]
    [InlineData("file:///C:/work/page.html:run.exe")]
    [InlineData("file:///C:/work/a%22b.html")]
    [InlineData("ms-settings:display")]
    public void Anything_else_is_not(string address) =>
        Assert.True(FileLink.LocalPath(new Uri(address)).HasNoValue);

    [Theory]
    [InlineData(@"C:\work\design\index.html")]
    [InlineData(@"C:\work\shot.PNG")]
    public void A_document_opens(string path) => Assert.Equal((FileLinkAction.Open, path), Plan(path));

    // Never started: a program, a script, a file that can carry macros, a shortcut dressed as a page, a file with no
    // type at all.
    [Theory]
    [InlineData(@"C:\work\setup.exe")]
    [InlineData(@"C:\work\run.ps1")]
    [InlineData(@"C:\work\report.docx")]
    [InlineData(@"C:\work\page.html.lnk")]
    [InlineData(@"C:\work\notes")]
    public void Any_other_file_is_only_shown(string path) => Assert.Equal((FileLinkAction.Reveal, path), Plan(path));

    [Fact]
    public void A_folder_opens_in_Explorer() => Assert.Equal((FileLinkAction.OpenFolder, @"C:\work\design"), Plan(@"C:\work\design"));

    [Fact]
    public void A_path_that_is_gone_opens_the_nearest_folder_above_it() =>
        Assert.Equal((FileLinkAction.OpenFolder, @"C:\work\design"), Plan(@"C:\work\design\old\light\index.html"));

    [Fact]
    public void A_path_on_a_drive_that_is_not_there_does_nothing() =>
        Assert.Equal(FileLinkAction.Nothing, Plan(@"Q:\gone\index.html").Action);
}
