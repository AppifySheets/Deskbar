namespace Deskbar.Hosting;

// WHAT THE SERVER ROLE READS OF ITS HOST'S SETTINGS (docs/superpowers/specs/2026-12-12-linux-session-host-design.md,
// decision 1). Before the extraction RemoteHosting took the whole WorkspaceManager for three values; a Linux host has no
// workspaces, so the server role now names what it reads and each host answers from its own store: the Windows app from
// AppState (WorkspaceHostSettings in Deskbar.App), the Linux host from ~/.config/deskbar/host.json (step 5).
//
// Read at each use, never cached by the caller: the person can change any of them while the host runs (`deskbar.cmd remote
// server off`, Manage), and a start refused or accepted must follow the setting as it is at that moment. The link's own
// settings (listen address, port) join this interface when RemoteLinkHost moves here, after the server-list work of
// Deskbar task 12bb31f2 has landed.
public interface IHostSettings
{
    /// <summary>Whether this machine runs sessions for the paired client at all (the role switch).</summary>
    bool RemoteServer { get; }

    /// <summary>The folder the clones of the client's repos go under; null or blank when none is set.</summary>
    string? RemoteWorkRoot { get; }

    /// <summary>Whether Claude tasks are on and able to run on this machine.</summary>
    bool ClaudeTasksInEffect { get; }
}
