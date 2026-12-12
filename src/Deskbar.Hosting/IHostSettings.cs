namespace Deskbar.Hosting;

// WHAT THE SERVER ROLE AND THE LINK READ OF THEIR HOST'S SETTINGS (docs/superpowers/specs/2026-12-12-linux-session-host-
// design.md, decision 1). Before the extraction RemoteHosting and RemoteLinkHost took the whole WorkspaceManager for a few
// values; a Linux host has no workspaces, so they now name what they read and each host answers from its own store: the
// Windows app from AppState (WorkspaceHostSettings in Deskbar.App), the Linux host from ~/.config/deskbar/host.json (step 5).
//
// Read at each use, never cached by the caller: the person can change any of them while the host runs (`deskbar.cmd remote
// server off`, Manage), and a start refused or accepted must follow the setting as it is at that moment. RemoteLinkHost
// re-reads the link's own settings (role, listen address, port) on every Changed pulse.
public interface IHostSettings
{
    /// <summary>
    /// Pulses whenever any setting may have changed; the reader reads the values again. It may pulse on changes that touch
    /// none of these values (the app's pulses on every state change), so a reader keeps only distinct values.
    /// </summary>
    IObservable<System.Reactive.Unit> Changed { get; }

    /// <summary>
    /// This machine's id on the link, the same across restarts. Made and stored the first time it is asked for, which may
    /// pulse Changed, so the link asks for it before it subscribes.
    /// </summary>
    Guid MachineId();

    /// <summary>Whether this machine runs sessions for the paired client at all (the role switch); the link listens only while it is on.</summary>
    bool RemoteServer { get; }

    /// <summary>The address the link listens on; null for the one ListenAddresses picks (the tailnet's, when there is one).</summary>
    string? RemoteListenAddress { get; }

    /// <summary>The port the link listens on; null for the default.</summary>
    int? RemotePort { get; }

    /// <summary>The folder the clones of the client's repos go under; null or blank when none is set.</summary>
    string? RemoteWorkRoot { get; }

    /// <summary>Whether Claude tasks are on and able to run on this machine.</summary>
    bool ClaudeTasksInEffect { get; }

    /// <summary>
    /// The most Claude sessions this machine runs at once (ClaudeMaxSessions in effect). A hosted start is refused once the
    /// machine runs that many, and the load report carries it (HostLoad.Cap), server-first placement PR 2.
    /// </summary>
    int ClaudeMaxSessions { get; }

    /// <summary>
    /// This server's labels (server-first placement PR 3, `remote labels`), sent in its Welcome's HostInfo so a client can
    /// send a task here by label. A default member, so a host with no such setting (a test's fake) sends none.
    /// </summary>
    IReadOnlyList<string> RemoteLabels => [];
}
