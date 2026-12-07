namespace Deskbar.Core.Domain;

// THE NAME OF A WORKSPACE MADE BY A BREAK-OUT (Deskbar task 5cdf68d4; WorkspaceManager.BreakOut.cs is the move). A
// break-out is one click with no dialog, so the new workspace needs a name nobody typed: the name the bar shows for the
// window in front (its title, which is the short name when the window was renamed, so a VS Code window named by its
// folder gives the folder). Petre renames the row afterwards if he wants something else.
//
// Two rules, both pure so the tests pin them:
//   - CUT to MaxLength characters, with an ellipsis, so a browser tab's long title cannot become a row label that
//     takes the bar's whole gutter. A blank title falls back to the process name, then to "Window".
//   - FREE among the names already taken (InsertWorkspace refuses a taken name, without case): "Code", then
//     "Code 2", "Code 3" and so on, the first that is free.
public static class BreakOutName
{
    // Long enough for a folder name or a short title, short enough for a row label and a strip's name tag.
    public const int MaxLength = 32;

    // The name for a workspace broken out around a window with this title and process, free among `taken`.
    public static string For(string title, string processName, IEnumerable<string> taken) =>
        Free(Cut(Wanted(title, processName)), taken.Select(t => t.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase));

    static string Wanted(string title, string processName) =>
        !string.IsNullOrWhiteSpace(title) ? title.Trim()
        : !string.IsNullOrWhiteSpace(processName) ? processName.Trim()
        : "Window";

    // One character of the budget goes to the ellipsis, and the cut never leaves a trailing space before it, nor half
    // of a surrogate pair (an emoji in a browser tab's title), which would be an invalid name in the desktop and in
    // state.json.
    static string Cut(string name) =>
        name.Length <= MaxLength ? name : name[..CutAt(name, MaxLength - 1)].TrimEnd() + "…";

    static int CutAt(string name, int at) => char.IsHighSurrogate(name[at - 1]) ? at - 1 : at;

    static string Free(string name, IReadOnlySet<string> taken) =>
        Enumerable.Range(1, int.MaxValue - 1)
            .Select(n => n == 1 ? name : $"{name} {n}")
            .First(candidate => !taken.Contains(candidate));
}
