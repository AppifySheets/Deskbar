using Deskbar.Core;
using Deskbar.Hosting;

namespace Deskbar.App.Remote;

// THE WINDOWS APP'S ANSWER TO IHostSettings (Deskbar.Hosting; design docs/superpowers/specs/2026-12-12-linux-session-host-
// design.md, decision 1). The server role used to take the whole WorkspaceManager and read these three off its State; it
// now reads them through this, which reads the same State at every call, so a setting changed in Manage or through
// `deskbar.cmd remote ...` counts at the next start exactly as before.
public sealed class WorkspaceHostSettings(WorkspaceManager manager) : IHostSettings
{
    public bool RemoteServer => manager.State.RemoteServer;
    public string? RemoteWorkRoot => manager.State.RemoteWorkRoot;
    public bool ClaudeTasksInEffect => manager.State.ClaudeTasksInEffect;
}
