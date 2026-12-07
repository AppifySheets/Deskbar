using System.Diagnostics;
using System.IO;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Claude;

// `claude attach <short id>` WITH NO WINDOW, for switching a running session's permission mode (Deskbar task 423db406,
// ModeSwitch in Core has the why and the loop). Its input is a pipe Deskbar writes keys into and its output a pipe
// Deskbar reads the footer from. Measured 2026-12-06 on Claude Code 2.1.337: attach draws the session and takes keys from
// a pipe as from a console, Shift+Tab (ESC [ Z) switches the mode, and ending the attach process leaves the session
// running (same pid): the attach is only a client of the session, which lives in Claude Code's daemon.
//
// Started the way ClaudeCli starts claude (the located claude.exe, the same variables stripped, a fresh PATH, UTF-8 so the
// footer's ⏸ and ⏵⏵ arrive whole). Disposing it ends the attach process, which the switch always does when it is through.
// Only if Deskbar itself exits mid-switch is an attach left behind with nobody reading it; it does the session no harm,
// and the next attach on the session (a window, or the next switch) takes the session from it.
public sealed class ClaudeAttach : IAttachedTerminal
{
    readonly Process process;
    readonly StringBuilder output = new();

    ClaudeAttach(Process process)
    {
        this.process = process;
        // Both streams into one buffer: the footer is on stdout, but nothing is lost if a version draws on stderr.
        Pump(process.StandardOutput);
        Pump(process.StandardError);
    }

    /// <summary>Attaches to the background session with this short id, in its folder, or says why it could not.</summary>
    public static Result<IAttachedTerminal> Open(string shortId, string? folder, string? executable = null)
    {
        if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
            return Result.Failure<IAttachedTerminal>($"the session's folder {folder} no longer exists");
        var program = executable is not null ? Maybe.From(executable) : ClaudeLocator.Find();
        if (program.HasNoValue) return Result.Failure<IAttachedTerminal>(ClaudeLocator.NotFound);
        var info = new ProcessStartInfo(program.Value)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        info.ArgumentList.Add("attach");
        info.ArgumentList.Add(shortId);
        if (!string.IsNullOrEmpty(folder)) info.WorkingDirectory = folder;
        ClaudeCli.StrippedVariables.ToList().ForEach(name => info.Environment.Remove(name));
        info.Environment["PATH"] = ToolLocator.FreshPath();
        try
        {
            return Process.Start(info) is { } started
                ? Result.Success<IAttachedTerminal>(new ClaudeAttach(started))
                : Result.Failure<IAttachedTerminal>("claude attach could not be started");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return Result.Failure<IAttachedTerminal>($"claude attach could not be started: {e.Message}");
        }
    }

    public string Output
    {
        get { lock (output) return output.ToString(); }
    }

    public void Send(string keys)
    {
        try
        {
            process.StandardInput.Write(keys);
            process.StandardInput.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The attach ended (another window took the session, say): the loop sees no new footer and says so.
        }
    }

    void Pump(StreamReader reader) =>
        Task.Run(async () =>
        {
            var chunk = new char[4096];
            try
            {
                int read;
                while ((read = await reader.ReadAsync(chunk, 0, chunk.Length)) > 0)
                    lock (output) output.Append(chunk, 0, read);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The process was ended under the read: what arrived is kept.
            }
        });

    // Ends the attach: only the client, never the session (see the header). The attach process alone, as the measurement
    // ended it (`timeout` on the attach), not its tree: nothing of the session must be caught in it. Whatever ending it
    // throws changes nothing.
    public void Dispose()
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: false);
        }
        catch (Exception e) when (e is AggregateException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or cannot be ended: nothing more to do.
        }
        process.Dispose();
    }
}
