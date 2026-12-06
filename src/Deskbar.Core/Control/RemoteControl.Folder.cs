using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Control;

// THE `folder` COMMAND (Deskbar task fa5dee8a): the remote twin of the workspace row menu's Folder submenu
// (FloatingBar.ClaudeFolder.cs, tasks 50b61120 and fe32c1a1), so a script or a Claude session can set the folder a
// workspace's tasks start Claude in without Petre's clicks. Task 50b61120 shipped the menu and left this as its
// follow-up: "a control-pipe command that sets the folder from a script".
//
//   folder <workspace>                  the folder, the folders the submenu offers, and the hidden ones, as JSON
//   folder <workspace> <path>           "Always start here" / "Choose a folder…": stored, and trusted for Claude Code
//   folder <workspace> none             "Clear folder"
//   folder <workspace> hide <path>      "Don't offer this"
//   folder <workspace> show-hidden      "Offer hidden folders again"
//
// WHY NOT `create --folder`: that already stores a folder on a workspace (task 6edcc65a), new or existing, but it is the
// New workspace dialog's twin and stores the path alone. The menu's choice also TRUSTS the folder in Claude Code's own
// file, and without that trust a background session there cannot start at all (ClaudeTaskActions, "a workspace's
// folder, chosen"). So setting a folder here goes through the same hand the menu's "Always start here" does,
// ClaudeTaskActions.KeepWorkspaceFolder: stored at once, trusted in the background, and no terminal, since nobody
// clicked in Deskbar and a window on Petre's screen is what task e143f762 removed from the menu too.
//
// A path must be absolute and must exist. The pipe carries only the arguments, not the caller's current folder, so a
// relative path would resolve against the running app's folder, which is never what the caller meant; and a typo would
// be stored and trusted, and every task on the workspace would then fail to start in a folder that is not there. The
// pipe still makes no folder on disk (as `create --folder` does not): the caller can, the app should not guess.
//
// Every path a caller gives goes through Folder (FolderPath.Normalise) first, as every other folder handed to the pipe
// does: E:/repos/x (CLAUDE_PROJECT_DIR, `pwd -W`), Git Bash's /e/repos/x, a stray quote the cmd shim leaves after a
// trailing backslash, and 8.3 short names all become the E:\repos\x the menu stores. Stored as E:/repos/x, the folder
// would be listed twice by the submenu, beside the guess E:\repos\x (ClaudeStart.FolderKey does not turn slashes), and a
// hidden E:/old/repo would hide nothing.
//
// The trust is the menu's own: written in the background, and only while Claude tasks are on (KeepWorkspaceFolder). The
// reply cannot say whether it was written, since it is not done yet when the reply goes.
//
// Every form answers with the same JSON as the bare `folder <workspace>`, read back from the state AFTER the change,
// as every workspace command's reply is (final review, M5), so a caller sees where it ended up.
public sealed partial class RemoteControl
{
    // One of the command's own words (none, hide, show-hidden), in any case: only the verb is lowered before Dispatch.
    static bool FolderWord(string given, string word) => string.Equals(given.Trim(), word, StringComparison.OrdinalIgnoreCase);

    // The bare form: what the submenu would show now.
    ControlReply FolderOf(string workspace) =>
        WorkspaceNamed(workspace).Match(w => Success(DescribeFolders(w.Id)), ControlReply.Fail);

    // "Always start here" (and "Choose a folder…", whose picker a script cannot answer, so it names the folder itself).
    ControlReply SetFolder(string workspace, string path) =>
        WorkspaceNamed(workspace)
            .Bind(w => ExistingFolder(path, Folder(path) ?? "").Bind(folder => KeepFolder(w.Id, folder)).Map(() => w.Id))
            .Match(id => Success(DescribeFolders(id)), ControlReply.Fail);

    // "Clear folder": the workspace's tasks go back to the guesses and the pick list.
    ControlReply ClearFolder(string workspace) =>
        WorkspaceNamed(workspace)
            .Bind(w => manager.SetWorkspaceFolder(w.Id, null).Map(() => w.Id))
            .Match(id => Success(DescribeFolders(id)), ControlReply.Fail);

    // "Don't offer this". Hiding needs no folder on disk: a folder that is gone is exactly one worth hiding. The
    // manager refuses the workspace's own folder with the reason. Normalised first (see the header), or a hidden
    // E:/old/repo would not match the guess E:\old\repo and would hide nothing.
    ControlReply HideFolder(string workspace, string path) =>
        WorkspaceNamed(workspace)
            .Bind(w => manager.HideWorkspaceFolder(w.Id, Folder(path) ?? "").Map(() => w.Id))
            .Match(id => Success(DescribeFolders(id)), ControlReply.Fail);

    // "Offer hidden folders again".
    ControlReply ShowHiddenFolders(string workspace) =>
        WorkspaceNamed(workspace)
            .Bind(w => manager.ShowHiddenWorkspaceFolders(w.Id).Map(() => w.Id))
            .Match(id => Success(DescribeFolders(id)), ControlReply.Fail);

    // Through the app's hand when it gave one (stored and trusted); without it (the tests, a copy with no Claude actions
    // yet) the folder is stored and nothing more, which is what the menu does with no KeepClaudeFolder either.
    Result KeepFolder(Guid workspaceId, string folder) =>
        workspaceFolders is { } hands ? hands.Keep(workspaceId, folder) : manager.SetWorkspaceFolder(workspaceId, folder);

    // Absolute and there (see the header), checked on the normalised form; an error names the caller's own spelling,
    // since that is what they typed.
    static Result<string> ExistingFolder(string given, string normalised) =>
        Result.Success(normalised)
            .Ensure(Path.IsPathFullyQualified,
                $"'{given}' is not an absolute path. Give the whole path, such as E:\\repos\\Deskbar: the running app cannot see the folder you call from.")
            .Ensure(Directory.Exists, folder => $"There is no folder {folder}. Create it first; Deskbar makes no folders.");

    // The submenu as data: the workspace's own folder, every folder it offers (the own one first, then the guesses "Don't
    // offer this" has not hidden; ClaudeTaskActions.OfferedFolders), and the hidden ones. Without the app's hand only the
    // own folder is offered, as the menu lists with no OfferedClaudeFolders.
    object DescribeFolders(Guid workspaceId)
    {
        var workspace = manager.State.Workspaces.First(w => w.Id == workspaceId);
        return new
        {
            name = workspace.Name,
            id = workspace.Id,
            folder = workspace.Folder,
            offered = workspaceFolders?.Offered(workspaceId)
                ?? (workspace.Folder is { } own ? [own] : (IReadOnlyList<string>)[]),
            hidden = workspace.HiddenFolders,
        };
    }
}

/// <summary>
/// What `folder` asks of the app (RemoteControl.Folder.cs, Deskbar task fa5dee8a): the folders the row menu's Folders
/// submenu offers for a workspace (ClaudeTaskActions.OfferedFolders), and its "Always start here", which stores a folder
/// on the workspace and trusts it for Claude Code in the background (ClaudeTaskActions.KeepWorkspaceFolder). Claude Code's
/// trust file and the editors' folders are the app's business, so the app hands both in.
/// </summary>
public sealed record WorkspaceFolderCommands(
    Func<Guid, IReadOnlyList<string>> Offered,
    Func<Guid, string, Result> Keep);
