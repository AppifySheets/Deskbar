using System.Diagnostics;
using System.IO;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Voice;
using Deskbar.Windows.Claude;

namespace Deskbar.Windows.Voice;

// GEMINI WRITES A NOTE DOWN, through Google's own Gemini CLI. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md,
// "Where the words come from" and "Pieces" (Voice/GeminiEngine). GeminiCall (Core) holds the call itself and why each
// argument is there; GeminiReply (Core) reads the answer; VoiceRoute (Core) decides which notes come here and what
// happens when this fails.
//
// FINDING THE CLI. `npm install -g @google/gemini-cli` puts gemini.cmd (and an extensionless sh script and a .ps1 beside
// it) in %APPDATA%\npm, which npm adds to the user's PATH. Find looks through ToolLocator.SearchFolders (Deskbar's own
// PATH, then the user's and the machine's as the registry holds them NOW, so a CLI installed while Deskbar runs is found
// at the next note) and then %APPDATA%\npm itself, for gemini.exe, gemini.cmd or gemini.bat, never the sh script or the
// .ps1. Asked fresh on every note and never cached: a lookup failure that can succeed later must not be cached (one of
// this repository's traps). Find only checks that a file exists: Deskbar never reads the CLI's tokens or its settings.
//
// RUNNING IT. A .cmd is a batch file, so it runs through cmd.exe: `cmd /d /v:off /c ""<gemini.cmd>" <arguments>"`, the line
// CommandLineQuoting.ForCmdRun writes and DetachedLauncher.RunOutsidePackage already uses (its quoting was measured
// against cmd and the C runtime; the prompt's parentheses sit inside quotes, where cmd leaves them alone). An .exe runs
// directly with its arguments one by one. No window: CreateNoWindow, so no console flashes up for the 7 seconds. The
// child gets Deskbar's environment (already cleaned of its hosts' variables at startup) with a fresh PATH (so the shim's
// `node` is found even when Node was installed after Deskbar started), GEMINI_CLI_TRUST_WORKSPACE=true, and NO_BROWSER=true
// so an expired sign-in fails fast instead of opening a browser and waiting out the timeout (unmeasured, see GeminiCall).
//
// WHY NOT ProgramStarter / DetachedLauncher: those start a program and let go of it, and this one's stdout is the whole
// point. ClaudeCli made the same call for `claude agents --json` and its reasoning holds here: the child lives at most
// for the call's timeout and leaves nothing behind, so there is nothing for the Store copy's breakaway to protect from the
// package being serviced. Under the Store copy (PackageIdentity.IsPackaged) the CLI is therefore a child of the package
// for those seconds. Not measured on a packaged install (docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md):
// the CLI's own files are in %USERPROFILE%\.gemini, outside the AppData folders the package virtualises, so its sign-in
// should read and refresh as it does outside. The risk the review named: if the CLI writes a refreshed token anywhere
// under AppData instead, that write lands in the package's private copy, and the user's own `gemini` in a terminal would
// keep the old token. The design's "Where the words come from" records this.
//
// ONE FOLDER PER CALL. The WAV is written as note.wav into a fresh folder of its own under Deskbar's voice temp folder
// (%TEMP%\Deskbar-voice\gemini-<guid>), the CLI runs there (the prompt's @note.wav is relative to it, and --approval-mode
// plan keeps it from touching anything), and the folder is deleted afterwards, whatever happened. A folder left by a crash
// is swept at the next start with the other leftovers (VoiceNotes.SweepTemp).
//
// ENDING IT. Stdout and stderr are read at once, so a full pipe on one cannot stall the CLI while this waits on the other.
// Past the call's timeout (GeminiCall.TimeoutFor the note's length, given by the caller), or when the note is thrown away (Esc while "Gemini is writing it down", the caller's
// token), the CLI and everything it started are killed (the shim's node, and the child node the CLI relaunches itself
// into), so nothing keeps running or holds the WAV. Every failure is a GeminiProblem, never an exception: the caller
// hands the note to Whisper and says why. A note thrown away before the CLI starts (Esc while the CLI is looked for or
// the WAV written) never starts it: the token is checked right before Process.Start.
public static class GeminiEngine
{
    // The names a runnable CLI has, in the order they are preferred in one folder.
    static readonly IReadOnlyList<string> Names = ["gemini.exe", "gemini.cmd", "gemini.bat"];

    // How long the pipes get to deliver their last bytes after the CLI has exited, and how long a killed CLI gets to go.
    static readonly TimeSpan PipeGrace = TimeSpan.FromSeconds(2);
    static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(5);

    /// <summary>The start of each call's folder name in the temp folder (see ONE FOLDER PER CALL); the sweep looks for it.</summary>
    public const string CallFolderPrefix = "gemini-";

    /// <summary>The full path of the Gemini CLI, or none when it is not installed (see FINDING THE CLI). A few File.Exists calls.</summary>
    public static Maybe<string> Find() =>
        ToolLocator.SearchFolders()
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"))
            .SelectMany(folder => Names.Select(name => Path.Combine(folder, name)))
            .FirstOrDefault(File.Exists) is { } found
            ? Maybe.From(found)
            : Maybe<string>.None;

    /// <summary>
    /// The note's words from Gemini: the recording written into a fresh folder of <paramref name="tempDir"/> by
    /// <paramref name="writeWav"/> (given the WAV's full path), the CLI run there for at most <paramref name="timeout"/>,
    /// its JSON read and its words checked against the note's <paramref name="duration"/> (GeminiReply.Read). Runs on the pool.
    /// </summary>
    public static Task<Result<string, GeminiProblem>> Transcribe(string tempDir, Func<string, Result> writeWav, TimeSpan duration, TimeSpan timeout,
        CancellationToken cancel) =>
        Task.Run(() => Find() is { HasValue: true } program
            ? InFolder(tempDir, folder => writeWav(Path.Combine(folder, GeminiCall.FileName)) is { IsFailure: true } unwritten
                ? Task.FromResult(Problem(GeminiFailure.Failed, $"the recording could not be written: {unwritten.Error}"))
                : Run(program.Value, folder, duration, timeout, cancel))
            : Task.FromResult(Problem(GeminiFailure.NotFound, "gemini is not on the PATH")));

    // Makes the call's own folder, hands it to `work`, and deletes it once `work` is through, whatever it answered.
    static async Task<Result<string, GeminiProblem>> InFolder(string tempDir, Func<string, Task<Result<string, GeminiProblem>>> work)
    {
        var folder = Path.Combine(tempDir, $"{CallFolderPrefix}{Guid.NewGuid():N}");
        var made = Result.Try(() => Directory.CreateDirectory(folder), e => e.Message);
        if (made.IsFailure) return Result.Failure<string, GeminiProblem>(new GeminiProblem(GeminiFailure.Failed, $"no folder for the call: {made.Error}"));
        try
        {
            return await work(folder).ConfigureAwait(false);
        }
        finally
        {
            Result.Try(() => Directory.Delete(folder, recursive: true));
        }
    }

    // Starts the CLI in `folder` and reads its answer (see RUNNING IT and ENDING IT).
    static async Task<Result<string, GeminiProblem>> Run(string program, string folder, TimeSpan duration, TimeSpan timeout, CancellationToken cancel)
    {
        // Thrown away while the CLI was looked for or the WAV written: nothing is started (see ENDING IT).
        if (cancel.IsCancellationRequested) return Problem(GeminiFailure.Cancelled, "the note was thrown away before the call");
        var info = StartInfo(program, folder);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return Problem(GeminiFailure.Failed, "gemini could not be started");
            // No input is ever sent: closing stdin now means a CLI that waits for some gets end-of-file at once.
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var expiry = new CancellationTokenSource(timeout);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(expiry.Token, cancel);
            try
            {
                await process.WaitForExitAsync(either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await End(process).ConfigureAwait(false);
                return cancel.IsCancellationRequested
                    ? Problem(GeminiFailure.Cancelled, "the note was thrown away")
                    : Problem(GeminiFailure.TimedOut, $"no answer within {timeout.TotalSeconds:0} s");
            }

            // The CLI is gone; give the pipes a moment for their last bytes, then use whatever arrived.
            var (output, errors) = await Drained(stdout, stderr).ConfigureAwait(false);
            return process.ExitCode == 0
                ? GeminiReply.Read(output, duration)
                : Problem(GeminiFailure.Failed, FailureText(process.ExitCode, output, errors));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // cmd or the exe could not be started, access denied: expected situations, so a value.
            return Problem(GeminiFailure.Failed, $"gemini could not be started: {e.Message}");
        }
    }

    // The start: a .cmd or .bat through cmd.exe with ForCmdRun's line, an .exe directly (see RUNNING IT).
    static ProcessStartInfo StartInfo(string program, string folder)
    {
        var batch = !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo(batch ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe") : program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = folder,
            // The CLI writes UTF-8; read with the console's ANSI code page, a Georgian transcript would arrive garbled.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // ForCmdRun's line goes verbatim (Arguments), never split again; an .exe takes its arguments one by one.
        if (batch) info.Arguments = CommandLineQuoting.ForCmdRun(program, GeminiCall.Arguments);
        else GeminiCall.Arguments.ToList().ForEach(info.ArgumentList.Add);
        info.Environment[GeminiCall.TrustVariable] = GeminiCall.TrustValue;
        info.Environment[GeminiCall.NoBrowserVariable] = GeminiCall.NoBrowserValue;
        info.Environment["PATH"] = ToolLocator.FreshPath();
        return info;
    }

    // Kills the CLI and everything it started, and waits briefly for it to go, so the folder can be deleted after. Killing
    // a tree can itself throw (a child that cannot be ended, the CLI exiting meanwhile, access denied); none of that
    // changes the answer, so it is swallowed here.
    static async Task End(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using var grace = new CancellationTokenSource(KillGrace);
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is AggregateException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            // Gone already, or going: nothing more to do.
        }
    }

    // Both streams' text, waiting at most PipeGrace for them once the CLI has exited: something the CLI started could
    // still hold a pipe open, and then what has arrived is used.
    static async Task<(string Output, string Errors)> Drained(Task<string> stdout, Task<string> stderr)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(PipeGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A pipe is still held open; use whatever has completed.
        }
        return (Completed(stdout), Completed(stderr));
    }

    static string Completed(Task<string> read) => read.IsCompletedSuccessfully ? read.Result.Trim() : "";

    // Why a call with a nonzero exit failed: the CLI's own error message when its JSON carries one (stdout, then stderr),
    // else the last line of stderr that is not its chatter, else the exit code.
    static string FailureText(int exitCode, string output, string errors) =>
        GeminiReply.ErrorIn(output)
            .Or(GeminiReply.ErrorIn(errors))
            .Or(errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(line => !line.StartsWith("Ripgrep is not available", StringComparison.Ordinal)
                                       && !line.StartsWith("Loaded cached credentials", StringComparison.Ordinal)) is { } line
                ? Maybe.From(line)
                : Maybe<string>.None)
            .GetValueOrDefault($"gemini exited with code {exitCode}");

    static Result<string, GeminiProblem> Problem(GeminiFailure kind, string detail) =>
        Result.Failure<string, GeminiProblem>(new GeminiProblem(kind, detail));
}
