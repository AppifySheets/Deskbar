using System.IO;
using System.Windows.Controls;
using CSharpFunctionalExtensions;

namespace Deskbar.App;

// A WORKSPACE'S FOLDER on the row menu (Deskbar task 50b61120). Petre: "Add an option to set the folder for the claude
// workows, which should also run claude and add permissions on that choice", with a screenshot of this menu.
//
// The folder itself is Workspace.Folder (task 6edcc65a): the New workspace dialog asks for it, `create --folder` sets
// it, and a task on the workspace with no session yet starts Claude there (ClaudeStart.NewTaskFolders). This is the way
// to set or change it on a workspace that already exists.
//
// THE FOLDERS SUBMENU (Deskbar task fe32c1a1; Petre: "offered folders should allow changing, possibly through right click
// on the workspace"). One item, "Folder…" while the workspace has none and "Folder: <name>" once it has one, so the menu
// still says where its tasks start without opening anything, opens a submenu of:
//   * every folder a task there could be offered (ClaudeTaskActions.OfferedFolders): the workspace's own folder, ticked,
//     then the guesses from earlier sessions and open editors, listed even while a folder is set so there is something
//     to move it to. Each opens two items: "Always start here" (ClaudeTaskActions.KeepWorkspaceFolder: the workspace's
//     folder from now on, trusted in the background) and "Don't offer this" (WorkspaceManager.HideWorkspaceFolder: gone
//     from the guesses for good). The set folder has "Clear folder" in place of both, since it is the user's own choice;
//   * "Choose a folder…": Windows' folder picker, and a pick goes to ClaudeTaskActions.ChooseWorkspaceFolder, which stores
//     it and trusts it for Claude Code, opening a terminal running `claude` there only when the trust could not be
//     written (task 50b61120's item; the terminal only as a fallback since task e143f762);
//   * "Offer hidden folders again", while "Don't offer this" has hidden any.
// The same two choices are on a right-click of a folder in the pick list itself (ClaudeTaskActions.PickList).
//
// The header is read from the STORED setting when the menu is built. A lazy menu is kept for the row's life
// (FloatingBar.LazyMenus.cs), but rows are rebuilt on every state change, and setting the folder is one, so the header
// cannot go stale where Petre can see it. The submenu's folders depend on the task list too, which changes without a
// rebuild (a new session), so they are read each time the submenu opens.
public partial class FloatingBar
{
    /// <summary>
    /// The Folders submenu's "Choose a folder…" (Deskbar task 50b61120): the App's ClaudeTaskActions.ChooseWorkspaceFolder,
    /// given the row's workspace. Unset (the tests), the submenu is not shown. The App always sets it; a click before its
    /// Claude actions exist does nothing, as "Start Claude on this" does then.
    /// </summary>
    internal Action<Guid>? ChooseClaudeFolder { get; init; }

    /// <summary>
    /// The folders the Folders submenu lists for a workspace (Deskbar task fe32c1a1): the App's
    /// ClaudeTaskActions.OfferedFolders. Unset, or before the actions exist, only the workspace's own folder is listed.
    /// </summary>
    internal Func<Guid, IReadOnlyList<string>>? OfferedClaudeFolders { get; init; }

    /// <summary>
    /// "Always start here" on the Folders submenu (Deskbar task fe32c1a1): the App's ClaudeTaskActions.KeepWorkspaceFolder,
    /// which stores the folder and trusts it in the background. Unset, the folder is stored and nothing more.
    /// </summary>
    internal Func<Guid, string, Result>? KeepClaudeFolder { get; init; }

    /// <summary>
    /// A folder chosen in the New workspace dialog, once the workspace exists (Deskbar task 50b61120): the App's
    /// ClaudeTaskActions.SetUpFolder, which trusts it for Claude Code and opens a terminal running `claude` there only when
    /// that trust could not be written. Unset,
    /// nothing more happens than storing it.
    /// </summary>
    internal Action<Guid, string>? FolderChosen { get; init; }

    /// <summary>The Folders submenu's items (Deskbar task fe32c1a1), for the tests.</summary>
    internal const string AlwaysStartHereText = ClaudeTaskActions.AlwaysStartHereItem;

    /// <inheritdoc cref="AlwaysStartHereText"/>
    internal const string DontOfferText = ClaudeTaskActions.DontOfferItem;

    /// <inheritdoc cref="AlwaysStartHereText"/>
    internal const string ClearFolderText = "Clear folder";

    /// <inheritdoc cref="AlwaysStartHereText"/>
    internal const string ShowHiddenFoldersText = "Offer hidden folders again";

    void AddClaudeFolderItems(ContextMenu menu, Guid workspaceId)
    {
        if (ChooseClaudeFolder is not { } choose) return;
        var folder = OwnFolder(workspaceId);
        var folders = new MenuItem { Header = FolderHeader(folder), Icon = MenuGlyph("📁") };
        // A placeholder child, so WPF draws the item as a submenu and raises SubmenuOpened; the real items replace it.
        folders.Items.Add(new MenuItem());
        folders.SubmenuOpened += (_, e) =>
        {
            // SubmenuOpened bubbles from nested submenus (a folder's own two items) too; only this item's opening refills.
            if (!ReferenceEquals(e.OriginalSource, folders)) return;
            FillFolderSubmenu(folders, workspaceId, choose);
        };
        menu.Items.Add(folders);
    }

    // The Folders submenu as it stands now: read when it opens (see the header).
    void FillFolderSubmenu(MenuItem folders, Guid workspaceId, Action<Guid> choose)
    {
        folders.Items.Clear();
        var own = OwnFolder(workspaceId);
        var offered = OfferedClaudeFolders?.Invoke(workspaceId)
            ?? own.Map(f => (IReadOnlyList<string>)[f]).GetValueOrDefault([]);
        offered.ToList().ForEach(folder => folders.Items.Add(OfferedFolderItem(workspaceId, folder,
            own.Map(o => string.Equals(Deskbar.Core.Tasks.ClaudeStart.FolderKey(o), Deskbar.Core.Tasks.ClaudeStart.FolderKey(folder),
                StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false))));
        if (offered.Count > 0) folders.Items.Add(new Separator());
        folders.Items.Add(FolderMenuItem(ClaudeTaskActions.ChooseFolderItem, () => choose(workspaceId)));
        if (manager.State.Workspaces.TryFirst(w => w.Id == workspaceId).Map(w => w.HiddenFolders.Count).GetValueOrDefault(0) is > 0 and var hidden)
            folders.Items.Add(FolderMenuItem($"{ShowHiddenFoldersText} ({hidden})",
                () => Report(manager.ShowHiddenWorkspaceFolders(workspaceId))));
    }

    // One offered folder: ticked when it is the workspace's own, with its two choices (or Clear folder) beneath.
    MenuItem OfferedFolderItem(Guid workspaceId, string folder, bool isOwn)
    {
        // A TextBlock header, so an underscore in a folder is not read as an access key. The tick is a glyph in the icon
        // column, not IsChecked: the Fluent theme's template for an item with a submenu draws no check mark (review).
        var item = new MenuItem { Header = new TextBlock { Text = folder }, Icon = isOwn ? MenuGlyph("✓") : null };
        if (isOwn)
            item.Items.Add(FolderMenuItem(ClearFolderText, () => Report(manager.SetWorkspaceFolder(workspaceId, null))));
        else
        {
            item.Items.Add(FolderMenuItem(AlwaysStartHereText, () => Report(KeepClaudeFolder is { } keep
                ? keep(workspaceId, folder)
                : manager.SetWorkspaceFolder(workspaceId, folder))));
            item.Items.Add(FolderMenuItem(DontOfferText, () => Report(manager.HideWorkspaceFolder(workspaceId, folder))));
        }
        return item;
    }

    static MenuItem FolderMenuItem(string text, Action click)
    {
        var item = new MenuItem { Header = new TextBlock { Text = text } };
        item.Click += (_, _) => click();
        return item;
    }

    Maybe<string> OwnFolder(Guid workspaceId) =>
        manager.State.Workspaces.TryFirst(w => w.Id == workspaceId).Bind(w => Maybe.From(w.Folder));

    // "Folder…", or "Folder: Deskbar" with the folder's last part: the whole path would make the menu as wide as the
    // path, and the last part is what tells one repo from another. A drive's root has no last part, so it shows whole
    // ("E:\"). Underscores are doubled because a menu item's header reads a single "_" as its access key and hides it,
    // so "stacks_contabo" would show as "stackscontabo". No "…" once a folder is set: the item opens a submenu, and the
    // folder's name is the information; "Folder…" keeps it because choosing one is what it leads to.
    internal static string FolderHeader(Maybe<string> folder) =>
        folder.Map(f => Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : f)
            .Map(name => $"Folder: {name.Replace("_", "__")}")
            .GetValueOrDefault("Folder…");
}
