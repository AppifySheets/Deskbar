using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Files attached to a comment by their path (TaskFiles, Deskbar-reports #11). An attachment is a line of its own, a link in
// angle brackets to a path on a drive of this machine; these pin how such lines are written, told apart from text, and
// refused when they point at a share or climb with "..", and what a click on one does for the user's own comment and for
// anyone else's.
[Trait("Category", "WindowsOnly")]
public class TaskFilesTests
{
    [Fact]
    public void Join_puts_one_line_per_file_after_the_text()
    {
        var markdown = TaskFiles.Join("Here they are", [@"C:\Docs\invoice-march.pdf", @"C:\Docs\spec v2.docx"]);

        Assert.Equal("Here they are\n\n[invoice-march.pdf](<C:\\Docs\\invoice-march.pdf>)\n[spec v2.docx](<C:\\Docs\\spec v2.docx>)", markdown);
    }

    [Fact]
    public void Join_with_no_files_is_the_text_as_it_was()
    {
        Assert.Equal("Just words  ", TaskFiles.Join("Just words  ", []));
    }

    [Fact]
    public void Join_of_files_alone_has_no_blank_line_in_front()
    {
        Assert.Equal("[a.txt](<D:\\a.txt>)", TaskFiles.Join("", [@"D:\a.txt"]));
    }

    [Fact]
    public void Join_swaps_square_brackets_in_the_label_and_keeps_the_path()
    {
        var markdown = TaskFiles.Join("", [@"C:\x\report [final].pdf"]);

        Assert.Equal("[report (final).pdf](<C:\\x\\report [final].pdf>)", markdown);
        Assert.Equal([@"C:\x\report [final].pdf"], TaskFiles.Split(markdown).Files);
    }

    [Fact]
    public void Split_reads_back_what_Join_wrote()
    {
        string[] files = [@"C:\Users\me\Documents\a#1.pdf", @"E:\work\folder with spaces", @"C:\x\100%.xlsx"];

        var parts = TaskFiles.Split(TaskFiles.Join("Look\nat these", files));

        Assert.Equal("Look\nat these", parts.Text);
        Assert.Equal(files, parts.Files);
    }

    [Fact]
    public void Split_shows_the_path_not_the_label()
    {
        var parts = TaskFiles.Split("[harmless.pdf](<C:\\tools\\setup.exe>)");

        Assert.Equal([@"C:\tools\setup.exe"], parts.Files);
        Assert.Equal("setup.exe", TaskFiles.NameOf(parts.Files[0]));
    }

    [Theory]
    [InlineData("See [the spec](<C:\\Docs\\spec.docx>) for details")] // inside a sentence
    [InlineData("[spec](C:\\Docs\\spec.docx)")] // not in angle brackets
    [InlineData("[share](<\\\\server\\share\\x.pdf>)")] // a share
    [InlineData("[climb](<C:\\Docs\\..\\Windows\\x.exe>)")] // a ".." segment
    [InlineData("[stream](<C:\\Docs\\page.html:run.exe>)")] // a second colon
    [InlineData("[slashes](<C:/Docs/spec.docx>)")] // forward slashes
    [InlineData("[web](<https://example.com/x.pdf>)")] // a web address
    [InlineData("[relative](<Docs\\spec.docx>)")] // not a full path
    public void A_line_that_is_not_an_attachment_stays_text(string line)
    {
        var parts = TaskFiles.Split(line);

        Assert.Empty(parts.Files);
        Assert.Equal(line, parts.Text);
    }

    [Fact]
    public void Join_leaves_out_a_path_that_is_not_ours()
    {
        Assert.Equal("Words", TaskFiles.Join("Words", [@"\\server\share\x.pdf"]));
    }

    [Theory]
    [InlineData(@"C:\a\b.pdf", false, "PDF")]
    [InlineData(@"C:\a\Makefile", false, "File")]
    [InlineData(@"C:\a\projects", true, "Folder")]
    public void KindOf_names_the_type(string path, bool folder, string kind)
    {
        Assert.Equal(kind, TaskFiles.KindOf(path, folder));
    }

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(412 * 1024, "412 KB")]
    [InlineData(3 * 1024 * 1024 + 512 * 1024, "3.5 MB")]
    [InlineData(48L * 1024 * 1024, "48 MB")]
    public void SizeOf_is_short(long bytes, string shown)
    {
        Assert.Equal(shown, TaskFiles.SizeOf(bytes));
    }

    [Theory]
    [InlineData(@"C:\a\spec.docx", true, FileLinkAction.Open)] // the user's own Word file opens
    [InlineData(@"C:\a\spec.docx", false, FileLinkAction.Reveal)] // a session's is only shown
    [InlineData(@"C:\a\setup.exe", true, FileLinkAction.Reveal)] // never started, even the user's own
    [InlineData(@"C:\a\run.ps1", true, FileLinkAction.Reveal)]
    [InlineData(@"C:\a\tool.pyw", true, FileLinkAction.Reveal)] // a type nobody listed is only shown
    [InlineData(@"C:\a\budget.xlsm", true, FileLinkAction.Reveal)] // a document that can carry macros is only shown
    [InlineData(@"C:\a\notes.pdf", false, FileLinkAction.Open)] // a PDF opens for anyone
    public void Plan_opens_the_users_own_files_but_never_runs_one(string path, bool own, FileLinkAction action)
    {
        var (planned, target) = TaskFiles.Plan(path, own, p => p == path, _ => false);

        Assert.Equal(action, planned);
        Assert.Equal(path, target);
    }

    [Fact]
    public void Plan_opens_a_folder_in_Explorer()
    {
        Assert.Equal((FileLinkAction.OpenFolder, @"C:\a\b"), TaskFiles.Plan(@"C:\a\b", true, _ => false, p => p == @"C:\a\b"));
    }

    [Fact]
    public void Plan_for_a_file_that_has_gone_opens_the_folder_above()
    {
        Assert.Equal((FileLinkAction.OpenFolder, @"C:\a"), TaskFiles.Plan(@"C:\a\gone.pdf", true, _ => false, p => p == @"C:\a"));
    }
}
