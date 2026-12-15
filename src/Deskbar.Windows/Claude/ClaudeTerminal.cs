using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Deskbar.Windows.Claude;

// THE HIDDEN ATTACH THAT TYPES (Deskbar task e139c2a4; why and what was measured: IClaudeTerminal in Core).
//
// `claude attach <short id>` runs in a pseudo console (CreatePseudoConsole) that no window shows. What it draws comes out
// of the console's output pipe and is kept here as plain text, escape sequences taken out; keys go into its input pipe as
// a terminal would send them (Esc is 0x1B, Enter is CR, a paste is wrapped in ESC[200~ and ESC[201~, the bracketed paste
// the attach turns on). The screen is read only for three markers of Claude Code's own terminal, each seen in the
// 2026-12-15 measurement: the prompt sign "❯" (drawn), "esc to interrupt" (a turn is under way) and "Interrupted" (the
// Esc took). Should a later Claude Code word them differently, a step fails and the caller takes its old road
// (`claude stop` and a resume), so nothing is lost, only the Esc.
//
// The child's environment is ClaudeCli's: the variables of a Claude host taken out (StrippedVariables), the fresh PATH.
public sealed class ClaudeTerminal(Action<string>? trace = null) : IClaudeTerminal
{
    // How long the attach may take to draw the session. Measured: about three seconds.
    static readonly TimeSpan DrawWithin = TimeSpan.FromSeconds(15);

    // The screen counts as drawn once it has shown the prompt and then stayed quiet this long, or, in a turn whose spinner
    // redraws several times a second and is never quiet, once the prompt has been on it for Settled (review of the branch).
    static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(700);
    static readonly TimeSpan Settled = TimeSpan.FromMilliseconds(1500);

    // How long the screen has to say the Esc took, or to show the turn the typed words started.
    static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(10);

    // A short id is what `claude --bg` prints and `claude agents` lists; anything else never reaches the command line.
    static readonly Regex ShortId = new("^[A-Za-z0-9-]{4,64}$", RegexOptions.Compiled);

    public Task<Result<IClaudeKeyboard>> Attach(string shortId, string? folder) =>
        !ShortId.IsMatch(shortId)
            ? Task.FromResult(Result.Failure<IClaudeKeyboard>($"\"{shortId}\" is not a session's short id."))
            : ClaudeLocator.Find() is { HasValue: true } program
                ? Task.Run(() => Open(program.Value, shortId, folder is not null && Directory.Exists(folder) ? folder : null))
                : Task.FromResult(Result.Failure<IClaudeKeyboard>(ClaudeLocator.NotFound));

    async Task<Result<IClaudeKeyboard>> Open(string program, string shortId, string? folder)
    {
        var started = Keyboard.Start(program, shortId, folder, trace);
        if (started.IsFailure) return Result.Failure<IClaudeKeyboard>(started.Error);
        var keyboard = started.Value;
        var drawn = await keyboard.Drawn(DrawWithin);
        if (drawn.IsSuccess) return Result.Success<IClaudeKeyboard>(keyboard);
        keyboard.Dispose();
        return Result.Failure<IClaudeKeyboard>(drawn.Error);
    }

    sealed class Keyboard : IClaudeKeyboard
    {
        readonly IntPtr console;
        readonly IntPtr process;
        readonly FileStream input;
        readonly SafeFileHandle outputRead;
        readonly string shortId;
        readonly Action<string>? trace;
        // What the attach has drawn, as plain text, and when it last drew. Written by the reader thread, read by the waits.
        readonly StringBuilder screen = new();
        readonly object gate = new();
        DateTime lastOutput = DateTime.UtcNow;
        int disposed;

        Keyboard(IntPtr console, IntPtr process, FileStream input, SafeFileHandle outputRead, string shortId, Action<string>? trace)
        {
            (this.console, this.process, this.input, this.outputRead, this.shortId, this.trace) = (console, process, input, outputRead, shortId, trace);
            new Thread(Read) { IsBackground = true, Name = $"claude attach {shortId}" }.Start();
        }

        public bool InTurn { get; private set; }

        public static Result<Keyboard> Start(string program, string shortId, string? folder, Action<string>? trace)
        {
            if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0))
                return Result.Failure<Keyboard>($"Could not make the attach's pipes ({Marshal.GetLastWin32Error()}).");
            if (!CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
            {
                inputRead.Dispose(); inputWrite.Dispose();
                return Result.Failure<Keyboard>($"Could not make the attach's pipes ({Marshal.GetLastWin32Error()}).");
            }
            // 120 by 40, a terminal's usual size: the markers fit on one line each.
            var made = CreatePseudoConsole(new Coord { X = 120, Y = 40 }, inputRead, outputWrite, 0, out var console);
            // The console holds its own copies of its ends of the pipes now.
            inputRead.Dispose(); outputWrite.Dispose();
            if (made != 0)
            {
                inputWrite.Dispose(); outputRead.Dispose();
                return Result.Failure<Keyboard>($"Could not make a pseudo console (0x{made:X8}).");
            }
            var attributes = IntPtr.Zero;
            var environment = IntPtr.Zero;
            try
            {
                var size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)
                    || !UpdateProcThreadAttribute(attributes, 0, PseudoConsoleAttribute, console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new InvalidOperationException($"the pseudo console could not be handed to the attach ({Marshal.GetLastWin32Error()})");
                var startup = new StartupInfoEx { Info = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = UseStdHandles }, Attributes = attributes };
                // MEASURED: without STARTF_USESTDHANDLES (and no handles) the attach wrote to Deskbar's own standard output
                // whenever that was redirected, and drew nothing into the pseudo console.
                environment = Marshal.StringToHGlobalUni(EnvironmentBlock());
                var commandLine = $"\"{program}\" attach {shortId}";
                if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfo | UnicodeEnvironment,
                        environment, folder, ref startup, out var info))
                    throw new InvalidOperationException($"`claude attach` could not start ({Marshal.GetLastWin32Error()})");
                CloseHandle(info.Thread);
                trace?.Invoke($"claude terminal: attached to {shortId} hidden (pid {info.ProcessId})");
                return new Keyboard(console, info.Process, new FileStream(inputWrite, FileAccess.Write), outputRead, shortId, trace);
            }
            catch (Exception e)
            {
                // The read end goes first: with nothing draining the output, closing the console could wait on it.
                inputWrite.Dispose(); outputRead.Dispose();
                ClosePseudoConsole(console);
                return Result.Failure<Keyboard>($"Could not attach to the session: {e.Message}");
            }
            finally
            {
                if (attributes != IntPtr.Zero) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
                if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
            }
        }

        // ClaudeCli's environment for the child: the Claude host's variables out, the PATH fresh. A block is the
        // variables sorted by name, each "name=value" ending in a NUL, and one more NUL after the last.
        static string EnvironmentBlock()
        {
            var variables = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .Select(entry => (Name: (string)entry.Key, Value: (string?)entry.Value ?? ""))
                .Where(variable => !ClaudeCli.StrippedVariables.Contains(variable.Name, StringComparer.OrdinalIgnoreCase)
                    && !variable.Name.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                .Append((Name: "PATH", Value: ToolLocator.FreshPath()))
                .OrderBy(variable => variable.Name, StringComparer.OrdinalIgnoreCase);
            return string.Concat(variables.Select(variable => $"{variable.Name}={variable.Value}\0")) + "\0";
        }

        // The reader: everything the attach draws, escape sequences taken out, appended to `screen`. Ends when the
        // console is closed (the pipe breaks).
        void Read()
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[8192];
            var chars = new char[8192 + 4];
            try
            {
                using var stream = new FileStream(outputRead, FileAccess.Read);
                int read;
                while ((read = stream.Read(bytes, 0, bytes.Length)) > 0)
                {
                    var count = decoder.GetChars(bytes, 0, read, chars, 0);
                    var plain = Plain(new string(chars, 0, count));
                    lock (gate)
                    {
                        screen.Append(plain);
                        // Only the latest screens matter; the markers are read near its end.
                        if (screen.Length > 200_000) screen.Remove(0, screen.Length - 100_000);
                        lastOutput = DateTime.UtcNow;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }

        // Escape sequences out: CSI (ESC [ ... final), OSC (ESC ] ... BEL or ESC \), and two-character ones.
        static readonly Regex Sequences = new(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)|\x1B[@-Z\\-_()=>78]", RegexOptions.Compiled);

        static string Plain(string text) => Sequences.Replace(text, " ");

        // The footers of Claude Code's dialogs (see Drawn).
        static readonly IReadOnlyList<string> DialogMarkers = ["Enter to select", "Esc to cancel", "to navigate"];

        (int Length, DateTime LastOutput) Now()
        {
            lock (gate) return (screen.Length, lastOutput);
        }

        string Since(int mark)
        {
            lock (gate) return mark < screen.Length ? screen.ToString(mark, screen.Length - mark) : "";
        }

        string Tail(int length)
        {
            lock (gate) return screen.ToString(Math.Max(0, screen.Length - length), Math.Min(length, screen.Length));
        }

        // Drawn: the prompt sign is on the screen and the attach has been quiet for a moment, so the status line under
        // it ("esc to interrupt" or not) is the session's present state, not a frame still on its way.
        public async Task<Result> Drawn(TimeSpan within)
        {
            var until = DateTime.UtcNow + within;
            DateTime? promptSince = null;
            while (DateTime.UtcNow < until)
            {
                if (Exited) return Result.Failure($"`claude attach {shortId}` exited: {Tail(300).Trim()}");
                var (length, last) = Now();
                if (promptSince is null && length > 0 && Since(0).Contains('❯')) promptSince = DateTime.UtcNow;
                if (promptSince is not null && (DateTime.UtcNow - last >= Quiet || DateTime.UtcNow - promptSince >= Settled))
                {
                    var tail = Tail(4000);
                    InTurn = tail.Contains("esc to interrupt", StringComparison.OrdinalIgnoreCase);
                    trace?.Invoke($"claude terminal: {shortId} drawn, {(InTurn ? "in a turn" : "idle")}");
                    // A DIALOG ON THE SCREEN (a permission prompt, a question) is never typed into: its options are picked
                    // by keys and Enter, so a paste and Enter could answer it, and an Esc there cancels it. Its footer
                    // names the keys ("Enter to select", "Esc to cancel"). The caller's `claude stop` road handles it.
                    return DialogMarkers.Any(marker => tail.Contains(marker, StringComparison.OrdinalIgnoreCase))
                        ? Result.Failure("the session shows a dialog, which keys could answer")
                        : Result.Success();
                }
                await Task.Delay(100);
            }
            return Result.Failure($"the session's screen was not drawn within {within.TotalSeconds:0} s");
        }

        public async Task<Result> Escape()
        {
            if (!InTurn) return Result.Success();
            var mark = Now().Length;
            var sent = await Send("\x1B");
            if (sent.IsFailure) return sent;
            var took = await Shows(mark, "Interrupted");
            trace?.Invoke($"claude terminal: Esc into {shortId} {(took ? "interrupted the turn" : "was not seen to take")}");
            if (took) InTurn = false;
            return took ? Result.Success() : Result.Failure($"the screen did not say the turn was interrupted within {AnswerWithin.TotalSeconds:0} s");
        }

        public async Task<Result<bool>> Type(string words)
        {
            // One paste: no Esc of the words' own may end it early, and every line break is a plain LF, which a paste
            // keeps inside the prompt instead of sending it.
            var text = words.Replace("\x1B", "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            if (text.Length == 0) return Result.Failure<bool>("there were no words to type");
            var mark = Now().Length;
            // MEASURED: the pseudo console still takes writes after `claude attach` has exited (bumped by another attach,
            // say), and they reach nobody. So an attach that is gone is a failure here, the words not sent.
            if (Exited) return Result.Failure<bool>("the hidden attach exited before the words were typed");
            var pasted = await Send($"\x1B[200~{text}\x1B[201~");
            if (pasted.IsFailure) return Result.Failure<bool>(pasted.Error);
            // A moment for the prompt to take the paste before Enter, as a person's Enter comes after the paste shows.
            await Task.Delay(500);
            if (Exited) return Result.Failure<bool>("the hidden attach exited before Enter, so the words were not sent");
            var entered = await Send("\r");
            // The paste went in and Enter did not: the words sit in the prompt unsent. Said as typed, so nobody sends them
            // a second time by another road; the waker's line tells Petre.
            if (entered.IsFailure) return Result.Success(false);
            var started = await Shows(mark, "esc to interrupt");
            trace?.Invoke($"claude terminal: typed {text.Length} characters into {shortId}, {(started ? "its turn began" : "no turn seen")}");
            return Result.Success(started);
        }

        async Task<bool> Shows(int mark, string marker)
        {
            var until = DateTime.UtcNow + AnswerWithin;
            while (DateTime.UtcNow < until)
            {
                if (Since(mark).Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
                await Task.Delay(100);
            }
            return false;
        }

        bool Exited => WaitForSingleObject(process, 0) == 0;

        // On the pool: a write into a pipe the attach is slow to read could otherwise hold the UI thread.
        Task<Result> Send(string keys) => Task.Run(() => SendNow(keys));

        Result SendNow(string keys)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(keys);
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
                return Result.Success();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                return Result.Failure($"the attach no longer takes keys: {e.Message}");
            }
        }

        // The attach ends; the session goes on (measured: killing the attach leaves the session running, idle or in its
        // turn). The pseudo console is closed after the process, with the reader still draining it, so the close never
        // waits on a full pipe.
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            // On the pool: the wait and the close below must never hold the UI thread that disposes.
            Task.Run(Close);
        }

        void Close()
        {
            TerminateProcess(process, 0);
            WaitForSingleObject(process, 2000);
            CloseHandle(process);
            try { input.Dispose(); } catch (IOException) { }
            ClosePseudoConsole(console);
            trace?.Invoke($"claude terminal: closed the hidden attach to {shortId}");
        }
    }

    // ---- Win32: the pseudo console and the process started in it ----

    const uint ExtendedStartupInfo = 0x00080000;   // EXTENDED_STARTUPINFO_PRESENT
    const uint UnicodeEnvironment = 0x00000400;    // CREATE_UNICODE_ENVIRONMENT
    const int UseStdHandles = 0x00000100;          // STARTF_USESTDHANDLES
    static readonly IntPtr PseudoConsoleAttribute = 0x00020016; // PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE

    [StructLayout(LayoutKind.Sequential)]
    struct Coord { public short X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);

    [DllImport("kernel32.dll")]
    static extern void ClosePseudoConsole(IntPtr console);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? application, string commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation info);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
}
