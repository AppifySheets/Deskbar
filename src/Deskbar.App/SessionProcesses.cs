using System.ComponentModel;
using System.Diagnostics;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

/// <summary>
/// The Windows half of End (ClaudeSessions.End.cs, Deskbar-reports #32): kills every Claude process that runs a session.
/// </summary>
static class SessionProcesses
{
    /// <summary>
    /// Kills, each with its whole process tree, every claude.exe whose command line names <paramref name="sessionId"/>
    /// (ClaudeSessionProcess.Runs: the daemon's pty host and the session under it) and the process the list gave
    /// (<paramref name="listedPid"/>), and answers how many trees it ended. The listed pid is killed only while it is still
    /// a claude process, since a pid outlives its process and Windows hands it out again. Run off the UI thread.
    /// </summary>
    public static int End(string sessionId, Maybe<int> listedPid)
    {
        var tree = new ProcessTree();
        var named = Process.GetProcessesByName("claude")
            .Select(process => { using (process) return process.Id; })
            .Where(id => tree.CommandLineOf(id).Map(line => ClaudeSessionProcess.Runs(line, sessionId)).GetValueOrDefault(false))
            .ToList();
        // A pty host's tree holds its session, so whichever is killed second may be gone already; Kill answers false then.
        var listed = listedPid.Where(IsClaude).Map(id => new[] { id }).GetValueOrDefault([]);
        return named.Concat(listed).Distinct().Count(Kill);
    }

    static bool IsClaude(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName.Equals("claude", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    // False when the process had gone already (a tree killed before it took this one), or cannot be ended.
    static bool Kill(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }
}
