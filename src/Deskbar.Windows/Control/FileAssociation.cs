using System.Runtime.InteropServices;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Windows.Control;

// The program a file type opens in, for a task's file link (Deskbar task d0c4530a, WorkspaceManager.OpenLinkHere): a
// PDF or a page whose type opens in a browser must get a new browser window on the desktop in front, as a web link
// does, or the browser puts it in its last active window on another desktop and Windows follows it there.
//
// Read with AssocQueryString for the type's DEFAULT verb (no verb named), which is what MarkdownBlocks.Open's shell open
// runs, the way the shell itself resolves a double click: it honours the user's choice for the
// type (UserChoice, e.g. MSEdgePDF) before the machine's default. MEASURED on a Windows 11 machine with Edge as the
// default: .pdf, .html and .svg answer msedge.exe; .txt answers Code.exe; .png, owned by a packaged app (Photos),
// answers HRESULT 0x80070483 and so nothing, which keeps the usual open, right for a program that is not a browser.
//
// Asked at each click rather than cached: the user can change the association while Deskbar runs.
public static class FileAssociation
{
    const int AssocfNoTruncate = 0x20;
    const int AssocfInitIgnoreUnknown = 0x400;
    const int AssocstrExecutable = 2;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int AssocQueryStringW(int flags, int str, string assoc, string? extra, StringBuilder? output, ref uint outputLength);

    /// <summary>
    /// The exe the shell's default verb runs for files with <paramref name="extension"/> (".pdf"), when it names one that
    /// exists; none for a type with no program, one a packaged app owns, or an extension that is empty.
    /// </summary>
    public static Maybe<string> OpenExeOf(string extension)
    {
        if (string.IsNullOrEmpty(extension)) return Maybe<string>.None;
        var length = 1024u;
        var output = new StringBuilder((int)length);
        var hr = AssocQueryStringW(AssocfNoTruncate | AssocfInitIgnoreUnknown, AssocstrExecutable, extension, null, output, ref length);
        var exe = output.ToString();
        return hr == 0 && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe) ? exe : Maybe<string>.None;
    }
}
