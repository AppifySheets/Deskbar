using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Hosting;

namespace Deskbar.App.Remote;

// A QUESTION'S RUN BUTTON ON THE SESSION'S MACHINE (server-first placement PR 3b, Petre's call 3; design
// docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Restart on another machine (PR 3b)").
//
// A session that runs on a paired server asks its question about ITS machine: the migration it wants run reaches the
// database only from there. So the Run button beside a command in such a task's text sends the command over the link
// (RunCommand), the server runs it headless in the session's folder (HostedCommandRuns), and the output comes back in pieces
// as it is written (RunOutput), the last one with the exit code. The task then gets the same reply a run on this PC posts
// (CommandRun.Reply), so the session reads it as any reply.
//
// The run on the server writes the very scripts a run here writes (CommandRun.Files) and starts the same PowerShell wrapper,
// only without a window: -NonInteractive, a hidden console, and stdin closed, so a command that waits for a key reads the
// end of its input instead of waiting for good; its PowerShell is also -NonInteractive, since a secure Read-Host reads the
// hidden console itself and waited for good all the same (Deskbar-reports #129, CommandRun.Files). Its output is read from the wrapper's output.txt as it grows, and its end
// from exit.txt, as ClaudeTaskActions reads a local run's.
//
// SHOWN LIVE HERE (Deskbar task 3cd9ec44). The pieces also go, as they arrive, to the RunMirror the caller passes:
// ClaudeTaskActions opens a read-only terminal on this PC that prints them (CommandRun.MirrorScript has the story).

/// <summary>
/// The server's half: runs one command headless in a hosted session's folder (RemoteHosting.RunFor hands it the request)
/// and answers with its output as it comes, ending with a piece that carries the exit code. Cold: each subscription is a run.
/// </summary>
public sealed class HostedCommandRuns(Func<RunTools> tools, Action<string> trace)
{
    static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    // The most bytes of output one piece carries (review of PR 3b): escaped as JSON, at worst six bytes each, it stays far
    // under the link's largest frame (LinkWire.MaxFrame, 1 MB), whose overflow would drop the whole link.
    const int MaxPiece = 64 * 1024;
    // As a local run is given up (ClaudeTaskActions.RunGivenUp): no run holds the link's bookkeeping for more than a day.
    static readonly TimeSpan GivenUp = TimeSpan.FromHours(12);
    // A run over SSH (Deskbar task 3cd9ec44) that the client's terminal has not started by then never will be: the login
    // failed or the window was closed. Long enough for a password or a host key prompt.
    static readonly TimeSpan NotStarted = TimeSpan.FromMinutes(5);

    public IObservable<HostedRunPiece> Run(HostedRunRequest request) =>
        Observable.Create<HostedRunPiece>(async (observer, cancel) =>
        {
            var shell = Enum.TryParse<CommandShell>(request.Shell, ignoreCase: true, out var named) ? named : CommandShell.PowerShell;
            var runTools = tools();
            var runFolder = Path.Combine(Path.GetTempPath(), "Deskbar", "runs", Guid.NewGuid().ToString("N")[..12]);
            Process? process = null;
            try
            {
                Directory.CreateDirectory(runFolder);
                // A private run's wrapper writes no output.txt (CommandRun, Deskbar-reports #82), so Drain finds nothing to
                // send and only the exit code goes back.
                // Headless unless it runs over SSH (Deskbar-reports #129): with no terminal to type into, a PowerShell prompt
                // must fail at once rather than wait for good (CommandRun.Files). Over SSH the user's terminal answers it.
                CommandRun.Files(new CommandToRun(request.Command, shell, request.Private), request.Folder, runFolder, runTools, headless: !request.Attended).ToList()
                    .ForEach(file => File.WriteAllBytes(Path.Combine(runFolder, file.Name), CommandRun.BytesOf(file)));
                var output = Path.Combine(runFolder, CommandRun.OutputFile);
                var exitFile = Path.Combine(runFolder, CommandRun.ExitFile);
                var startedFile = Path.Combine(runFolder, CommandRun.StartedFile);
                // RUN OVER SSH (Deskbar task 3cd9ec44): nothing starts here. The client's terminal logs in and runs the
                // wrapper itself, interactive, and the files it writes are read below as a headless run's are.
                if (request.Attended)
                    observer.OnNext(new HostedRunPiece("", null, CommandRun.OverSshCommand(runFolder)));
                else
                    process = StartHeadless(request, runTools, runFolder);
                // The output's tail: how far it was read, and a decoder that keeps a character split between two reads.
                var read = 0L;
                var decoder = new UTF8Encoding(false).GetDecoder();
                // Everything written so far, sent a piece of at most MaxPiece bytes at a time (review of PR 3b): one read of a
                // chatty command's whole output, escaped as JSON, could pass the link's largest frame and drop the link.
                void Drain()
                {
                    while (true)
                    {
                        var (text, next) = Tail(output, read, decoder, MaxPiece);
                        var full = next - read == MaxPiece;
                        read = next;
                        if (text.Length > 0) observer.OnNext(new HostedRunPiece(text, null));
                        if (!full) return;
                    }
                }
                var began = DateTimeOffset.UtcNow;
                var deadline = began + GivenUp;
                while (true)
                {
                    await Task.Delay(Poll, cancel).ConfigureAwait(false);
                    // The wrapper writes exit.txt after the output is complete, so the output is drained after it is read.
                    // The wrapper gone with no exit.txt is an end too: a headless one's own process, or for a run over SSH
                    // the PowerShell its terminal started, whose id the wrapper wrote into started.txt (the window closed
                    // mid-run). Exit 1 then, as ExitCodeOf reads a run that could not say.
                    var exit = ExitOf(exitFile)
                        .Or(() => (process is not null ? process.HasExited : WrapperGone(startedFile)) && ExitOf(exitFile).HasNoValue
                            ? Maybe.From(process is { ExitCode: not 0 } ? process.ExitCode : 1)
                            : Maybe<int>.None);
                    Drain();
                    if (exit.TryGetValue(out var code))
                    {
                        observer.OnNext(new HostedRunPiece("", code));
                        break;
                    }
                    // A run over SSH that never started: the terminal did not log in or was closed first.
                    if (request.Attended && !File.Exists(startedFile) && DateTimeOffset.UtcNow - began > NotStarted)
                        throw new InvalidOperationException($"the SSH terminal did not start it within {NotStarted.TotalMinutes:0} minutes");
                    if (DateTimeOffset.UtcNow <= deadline) continue;
                    observer.OnNext(new HostedRunPiece($"\n[given up after {GivenUp.TotalHours:0} hours]", 1));
                    break;
                }
                observer.OnCompleted();
            }
            catch (OperationCanceledException)
            {
                // Unsubscribed (the link host stopping): nothing more to say.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                trace($"hosted command runs: {e.Message}");
                observer.OnError(e);
            }
            finally
            {
                // A run cut short leaves no command running here on its own.
                if (process is { HasExited: false }) Result.Try(() => process.Kill(entireProcessTree: true));
                process?.Dispose();
                Result.Try(() => Directory.Delete(runFolder, recursive: true));
            }
        });

    // A headless run (Deskbar task 3cd9ec44 moved it here unchanged): a hidden console of its own (CreateNoWindow), so the
    // command's console calls work and nothing shows on this PC's desktop; stdin redirected and closed at once, so a prompt
    // reads end of input.
    static Process StartHeadless(HostedRunRequest request, RunTools runTools, string runFolder)
    {
        var start = new ProcessStartInfo(runTools.PowerShell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            WorkingDirectory = request.Folder,
        };
        new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(runFolder, CommandRun.WrapperFile) }
            .ToList().ForEach(start.ArgumentList.Add);
        var process = Process.Start(start) ?? throw new InvalidOperationException($"{runTools.PowerShell} did not start");
        process.StandardInput.Close();
        return process;
    }

    // Whether the wrapper a run over SSH started has gone: started.txt names its process id (CommandRun.Wrapper), and no
    // process by that id is left. Not gone while it has not started, or when the file holds no id yet.
    //   By the id alone, never HasExited (review): an SSH logon of an administrator gets an elevated token, whose process
    //   this unelevated Deskbar cannot open, so HasExited threw on every poll and a closed terminal was never noticed.
    //   GetProcessById finds a process without opening it.
    static bool WrapperGone(string startedFile)
    {
        try
        {
            if (!File.Exists(startedFile) || !int.TryParse(File.ReadAllText(startedFile).Trim(), out var id)) return false;
            using var wrapper = Process.GetProcessById(id);
            return false;
        }
        catch (ArgumentException)
        {
            // No process by that id: it has gone.
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The text added to the file since `from`, decoded, and the new length read. Nothing while the file is not there yet.
    // At most `most` bytes, so one piece stays well under the link's largest frame once escaped.
    static (string Text, long Next) Tail(string path, long from, Decoder decoder, int most)
    {
        try
        {
            if (!File.Exists(path)) return ("", from);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= from) return ("", from);
            var bytes = new byte[Math.Min(stream.Length - from, most)];
            stream.Seek(from, SeekOrigin.Begin);
            stream.ReadExactly(bytes);
            var chars = new char[decoder.GetCharCount(bytes, 0, bytes.Length)];
            decoder.GetChars(bytes, 0, bytes.Length, chars, 0);
            return (new string(chars), from + bytes.Length);
        }
        catch (IOException)
        {
            return ("", from);
        }
    }

    static Maybe<int> ExitOf(string path)
    {
        try
        {
            return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var code) ? code : Maybe<int>.None;
        }
        catch (IOException)
        {
            return Maybe<int>.None;
        }
    }
}

/// <summary>
/// The client's half: sends a command to the server a hosted session runs on and answers with the reply its output makes,
/// once, when the run ends (the shape ClaudeTaskActions.RunCommand answers with for a run here). Called on the UI thread.
/// </summary>
public sealed class RemoteRunSender(TaskService tasks, IRemoteLink link, IScheduler ui, Action<string> trace)
{
    static readonly TimeSpan GivenUp = TimeSpan.FromHours(12);

    /// <summary>
    /// Runs <paramref name="run"/> on the server <paramref name="session"/> runs on. A failure, before anything was sent,
    /// says why it cannot (the server not paired, not connected, or an older Deskbar). A run the server could not start, or
    /// whose link dropped, ends the observable with an error and says so in the task's thread. Each piece of output goes to
    /// <paramref name="mirror"/> as it arrives, then the exit code or why the run failed (Deskbar task 3cd9ec44).
    /// </summary>
    public Result<IObservable<string>> Run(Guid taskId, TaskSession session, CommandToRun run, RunMirror mirror)
    {
        if (!session.Host.TryGetValue(out var serverId)) return Result.Failure<IObservable<string>>("This session runs on this PC.");
        if (!link.Servers.Find(serverId).TryGetValue(out var server))
            return Result.Failure<IObservable<string>>("The server this session runs on is no longer paired, so the command cannot run there.");
        var name = SessionPlacement.NameOf(server);
        if (server.Status.State != LinkState.Connected)
            return Result.Failure<IObservable<string>>($"{name}, where this session runs, is not connected, so the command cannot run there now.");
        if (!server.Offers(LinkFeatures.RemoteRun))
            return Result.Failure<IObservable<string>>($"{name} runs a Deskbar that cannot run commands yet; update it there first.");
        // An older server would ignore Private, write the output to its disk and send it over the link (Deskbar-reports #82).
        if (run.Private && !server.Offers(LinkFeatures.PrivateRun))
            return Result.Failure<IObservable<string>>($"{name} runs a Deskbar that cannot keep a private command's output to itself; update it there first.");
        // An older server would run a run over SSH headless instead (Deskbar task 3cd9ec44).
        if (run.OverSsh && !server.Offers(LinkFeatures.AttendedRun))
            return Result.Failure<IObservable<string>>($"{name} runs a Deskbar that cannot run a command over SSH yet; update it there first.");
        var id = Guid.NewGuid();
        var command = new RunCommand(id, taskId, session.Id, run.Shell.ToString(), run.Command, run.Private, run.OverSsh);
        trace($"remote runs: {id:N} for task {taskId} goes to {name} ({run.Shell}, {run.Command.Length} characters)");
        tasks.Note(taskId, $"Running the command on {name}, where this session runs{(run.OverSsh ? ", in a terminal here that logs in over SSH" : "")}. "
                + (run.Private ? "It is private: only its exit code comes back here when it ends." : "Its output comes back here when it ends."))
            .TapError(e => trace($"remote runs: no note on {taskId}: {e}"));
        return Result.Success(Observable.Create<string>(observer =>
        {
            // SETTLED ONCE (review of Deskbar-reports #129): the run's end and a failure come on the link's thread, a Stop on
            // the UI thread, and disposing the subscription cannot halt an end already being handled. Whichever settles
            // the run first goes on; the others do nothing, so a stopped run never also replies, and the observer is
            // never called from two threads at once.
            var settled = 0;
            bool Settle() => Interlocked.Exchange(ref settled, 1) == 0;
            void Fail(string why)
            {
                if (!Settle()) return;
                trace($"remote runs: {id:N} on {name}: {why}");
                ui.Schedule(() => tasks.Note(taskId, $"The command did not finish on {name}: {why}").TapError(e => trace($"remote runs: no note on {taskId}: {e}")));
                mirror.Failed(why);
                observer.OnError(new InvalidOperationException(why));
            }
            // The pieces of THIS run from THIS server; a link that drops mid-run ends it, since its pieces would never come.
            var pieces = link.FromServer.Of<RunOutput>().Where(m => m.Server == serverId && m.Message.Id == id).Select(m => m.Message);
            var dropped = link.Changed
                .Where(_ => link.Servers.Find(serverId).Map(s => s.Status.State != LinkState.Connected).GetValueOrDefault(true))
                .Select(_ => new RunOutput(id, long.MaxValue, "", null, $"the link to {name} dropped during the run, so the rest of its output did not come back"));
            var subscription = pieces.Merge(dropped)
                // To the mirror window as each piece comes (Deskbar task 3cd9ec44); a private run's output never, whatever
                // an older server sent. Merge hands them on one at a time, in the order they came.
                .Do(piece =>
                {
                    if (piece.Error is null && piece.Text.Length > 0 && !run.Private) mirror.Output(piece.Text);
                    // A run over SSH: the server wrote its scripts, so the terminal can log in and start it (task 3cd9ec44).
                    if (piece.Attend is { Length: > 0 } attend) mirror.Attend?.Invoke(attend);
                })
                .Scan(ImmutableList<RunOutput>.Empty, (all, piece) => all.Add(piece))
                .FirstAsync(all => all[^1].ExitCode.HasValue || all[^1].Error is not null)
                .Timeout(GivenUp)
                .Subscribe(all =>
                {
                    var last = all[^1];
                    if (last.Error is { } error)
                    {
                        Fail(error);
                        return;
                    }
                    if (!Settle()) return;
                    // In the order the server wrote them (one socket keeps it, Seq says it anyway).
                    var output = string.Concat(all.OrderBy(p => p.Seq).Select(p => p.Text));
                    trace($"remote runs: {id:N} on {name} ended with {last.ExitCode}");
                    // The mirror's end comes after its last piece (the Do above ran for every one), so its window has it all.
                    mirror.Ended(last.ExitCode!.Value);
                    // A private run's reply is its exit code alone, whatever an older server sent (Deskbar-reports #82).
                    observer.OnNext(CommandRun.ReplyOf(run, output, last.ExitCode!.Value));
                    observer.OnCompleted();
                }, e => Fail(e is TimeoutException ? $"no end came within {GivenUp.TotalHours:0} hours" : e.Message));
            // Sent only once the answer is listened for, so a quick run's pieces cannot come first.
            _ = link.ToServer(serverId, command).ContinueWith(sent =>
            {
                if (sent.IsFaulted || sent.Result.IsFailure) Fail($"it was not sent: {(sent.IsFaulted ? sent.Exception?.GetBaseException().Message : sent.Result.Error)}");
            }, TaskScheduler.Default);
            // STOP (Deskbar-reports #129): a server that can end a run (LinkFeatures.RunStop) gets the caller a Stop. Stopping
            // listens no more, so neither the server's last answer nor a dropped link fails the run afterwards, ends the run
            // with no reply (as a stopped run on this PC does, PageRun.Stop), and asks the server to end the command and
            // its process tree. A stop the server never got is said on the task: the command may still run there.
            if (mirror.Stoppable is { } stoppable && server.Offers(LinkFeatures.RunStop))
                stoppable(() =>
                {
                    // Ended or failed already: the page shows that end as it comes, and there is nothing to stop.
                    if (!Settle()) return false;
                    subscription.Dispose();
                    trace($"remote runs: {id:N} on {name} stopped by the user");
                    tasks.Note(taskId, $"You stopped the command on {name}, so nothing went back to the session.")
                        .TapError(e => trace($"remote runs: no note on {taskId}: {e}"));
                    observer.OnCompleted();
                    _ = link.ToServer(serverId, new RunStop(id)).ContinueWith(sent =>
                    {
                        if (!sent.IsFaulted && sent.Result.IsSuccess) return;
                        var why = sent.IsFaulted ? sent.Exception?.GetBaseException().Message : sent.Result.Error;
                        trace($"remote runs: the stop of {id:N} did not reach {name}: {why}");
                        ui.Schedule(() => tasks.Note(taskId, $"The stop did not reach {name} ({why}), so the command may still be running there.")
                            .TapError(e => trace($"remote runs: no note on {taskId}: {e}")));
                    }, TaskScheduler.Default);
                    return true;
                });
            return subscription;
        }));
    }

    /// <summary>The Run button's hover text for a hosted session's command: which PC, which shell, no window, where the output goes.</summary>
    /// <remarks>
    /// Empty for a run over SSH through a server whose Deskbar cannot do one: the right-click item is offered only when
    /// this is not empty (MarkdownBlocks.RunButton), so it does not show only to fail.
    /// </remarks>
    public string Describe(TaskSession session, CommandToRun run) =>
        run.OverSsh && !session.Host.Bind(link.Servers.Find).Map(s => s.Offers(LinkFeatures.AttendedRun)).GetValueOrDefault(false)
            ? ""
            : run.OverSsh
            ? $"Run on {NameOf(session)} over SSH, in {CommandRun.NameOf(run.Shell)}, in a terminal here you can type into\n" +
              "Folder: the session's folder there; needs SSH to that PC, as Open Claude does\n" +
              (run.Private
                  ? "Private: only the exit code goes back to the session; the output stays in the terminal"
                  : "The output goes back to the session when it ends")
            : run.InPage
            ? $"Run on {NameOf(session)}, where this session runs, in {CommandRun.NameOf(run.Shell)}, with no window\n" +
              "Folder: the session's folder there; a prompt for a key gets none\n" +
              (run.Private
                  ? "Private: only the exit code shows here and goes back to the session"
                  : "The output shows on this page, above the comment box, as it comes, and goes back to the session when it ends")
            : $"Run on {NameOf(session)}, where this session runs, in {CommandRun.NameOf(run.Shell)}\n" +
        "Folder: the session's folder there; a prompt for a key gets none\n" +
        (run.Private
            ? "A window here shows the command and its exit code. Private: only the exit code goes back to the session; the output is shown nowhere"
            : "A window here shows its output as it comes, which goes back to the session when it ends");

    /// <summary>The name of the server a hosted session runs on, as the notes and the mirror window say it.</summary>
    public string NameOf(TaskSession session) =>
        session.Host.Bind(link.Servers.Find).Map(SessionPlacement.NameOf).GetValueOrDefault("the PC this session runs on");
}
