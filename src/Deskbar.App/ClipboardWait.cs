using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CSharpFunctionalExtensions;

namespace Deskbar.App;

// A BUSY CLIPBOARD WAITS INSTEAD OF FAILING IN SILENCE (Deskbar-reports #21: "copying/pasting images/text fails
// sometimes. I need to minimize the window and open it again, to make it work", Windows Server 2022 over remote desktop).
//
// The clipboard is one per session and only one program can have it open at a time. Over remote desktop rdpclip.exe
// opens it every time the clipboard changes on either side, to carry the new content across, and it holds it for as
// long as the copy takes on the network. The moment that happens most is the moment a person pastes: copy on the own
// machine, click into the remote session, press Ctrl+V.
//
// What WPF does then, read in its source (dotnet/wpf TextEditorCopyPaste, and the shared ClipboardCore under it):
//   - Every clipboard call retries ten times, 100 ms apart, with Thread.Sleep on the UI thread: a second of a frozen
//     window per call.
//   - A text box's Paste first asks whether it can paste, which reads the clipboard; a CLIPBRD_E_CANT_OPEN there is
//     caught and answered "cannot", so Ctrl+V does nothing at all. Copy and Cut catch the same failure and return.
//   - Nothing is shown and nothing is logged. To the person the keys just did not work, and trying again a little
//     later (after minimizing and restoring, say) finds the clipboard free.
// Deskbar's own picture paste (PicturePaste) read the clipboard the same way and dropped the failure the same way.
//
// So every text box in the app now looks first. Ctrl+V or Shift+Insert, and the Copy and Cut commands (Ctrl+C, Ctrl+X,
// the context menu), check whether another program holds the clipboard open (OpenClipboard, closed again at once: no
// side effect, and it answers without WPF's second of retries). Free, everything runs as it always did. Held, the
// key or command is taken, the box stays live, and a DispatcherTimer looks again every 100 ms for up to Patience; as
// soon as the clipboard is free the paste, copy or cut runs. Still held after that, a one-line note by the box says
// nothing was pasted or copied and names the program holding the clipboard, so the next report can say "rdpclip".
// Each wait is traced (ClickTrace) and the last one is kept for the debug dump (Last), which a report attaches even
// with tracing off.
//
// Our own copies (a click on code in a comment, "Copy link") go through WhenFree too, so they wait the same way.
static class ClipboardWait
{
    /// <summary>How long a paste or copy waits for the clipboard before saying it could not.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

    /// <summary>The note when a paste gave up: the clipboard stayed held by <paramref name="holder"/>.</summary>
    internal static string NotPastedNote(string holder) => $"Not pasted: the clipboard is busy ({holder} has it open)";

    /// <summary>The note when a copy gave up: the clipboard stayed held by <paramref name="holder"/>.</summary>
    internal static string NotCopiedNote(string holder) => $"{MarkdownBlocks.NotCopiedNote} ({holder} has it open)";

    /// <summary>The last wait for the clipboard, for the debug dump: when, what, how it ended. Null until one happens.</summary>
    internal static string? Last { get; private set; }

    // Every text box and rich text box in the process, whichever window it is in: registered once, at startup (the App
    // calls Start), as OwnToolTips does. Class handlers run before the box's own handlers, so a held clipboard is caught
    // before anything else reads it.
    static ClipboardWait()
    {
        EventManager.RegisterClassHandler(typeof(TextBoxBase), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown));
        EventManager.RegisterClassHandler(typeof(TextBoxBase), CommandManager.PreviewExecutedEvent, new ExecutedRoutedEventHandler(OnPreviewExecuted));
    }

    /// <summary>Touches the class so its static constructor has registered the handlers.</summary>
    public static void Start() { }

    /// <summary>
    /// Runs <paramref name="run"/> now if the clipboard is free, or as soon as it is free within <see cref="Patience"/>,
    /// without blocking the thread meanwhile; <paramref name="gaveUp"/> with the holder's name if it stays held. True when
    /// it ran at once. <paramref name="busy"/> and <paramref name="patience"/> are the tests' (left null, the real ones).
    /// </summary>
    public static bool WhenFree(string what, Action run, Action<string> gaveUp,
        Func<Maybe<string>>? busy = null, TimeSpan? patience = null)
    {
        var probe = busy ?? Holder;
        var holder = probe();
        if (holder.HasNoValue)
        {
            run();
            return true;
        }
        Wait(what, holder.Value, run, gaveUp, probe, patience ?? Patience);
        return false;
    }

    /// <summary>Who holds the clipboard open right now: None when it is free.</summary>
    public static Maybe<string> Holder()
    {
        // Open and close at once: nothing is emptied or set, so the clipboard's content and owner stay as they were.
        if (OpenClipboard(0))
        {
            CloseClipboard();
            return Maybe<string>.None;
        }
        return HolderName(GetOpenClipboardWindow());
    }

    // The process behind the window that has the clipboard open, by its exe name (rdpclip, say). A program that opened it
    // without a window, or one already gone, is "another program".
    static string HolderName(nint window)
    {
        const string unknown = "another program";
        if (window == 0) return unknown;
        _ = GetWindowThreadProcessId(window, out var pid);
        return pid == 0 ? unknown : Result.Try(() =>
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }).GetValueOrDefault(unknown);
    }

    static void Wait(string what, string holder, Action run, Action<string> gaveUp, Func<Maybe<string>> probe, TimeSpan patience)
    {
        Note($"{what} waits: the clipboard is held by {holder}");
        var waited = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = Every };
        timer.Tick += (_, _) =>
        {
            var now = probe();
            if (now.HasNoValue)
            {
                timer.Stop();
                Note($"{what} went ahead after {waited.ElapsedMilliseconds} ms (held by {holder})");
                run();
                return;
            }
            if (waited.Elapsed < patience) return;
            timer.Stop();
            Note($"{what} gave up after {waited.ElapsedMilliseconds} ms, the clipboard still held by {now.Value}");
            gaveUp(now.Value);
        };
        timer.Start();
    }

    /// <summary>A line about the clipboard for the trace and for <see cref="Last"/>, so the debug dump carries it too.</summary>
    internal static void Note(string line)
    {
        ClickTrace.Write($"clipboard: {line}");
        Last = $"{DateTime.Now:MM-dd HH:mm:ss} {line}";
    }

    // --- every text box ------------------------------------------------------------------------------------------

    // The boxes that take pictures (PicturePaste.Take): what a paste of pictures goes to. A box not here pastes text only.
    static readonly ConditionalWeakTable<TextBoxBase, Func<IDataObject, bool>> PictureTakers = new();

    // Boxes with a paste waiting for the clipboard: a second Ctrl+V meanwhile is taken, so the paste lands once.
    static readonly ConditionalWeakTable<TextBoxBase, object> Waiting = new();

    /// <summary>Pastes on <paramref name="box"/> that hold pictures go to <paramref name="take"/> (see PicturePaste).</summary>
    internal static void TakePictures(TextBoxBase box, Func<IDataObject, bool> take) => PictureTakers.AddOrUpdate(box, take);

    // Set while a waited copy or cut runs again, so this handler lets it through rather than look a second time.
    [ThreadStatic] static bool replaying;

    static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not TextBoxBase { IsReadOnly: false, IsEnabled: true } box || !IsPaste(e)) return;
        if (Waiting.TryGetValue(box, out _))
        {
            e.Handled = true;
            return;
        }
        var held = Holder();
        if (held.HasNoValue)
        {
            // Free: pictures go to the box's taker; text is left to the box, which pastes it as it always did.
            e.Handled = TookPictures(box);
            return;
        }
        // Held: the key is taken so the box does not try (and freeze for a second, and do nothing).
        e.Handled = true;
        Waiting.AddOrUpdate(box, box);
        Wait("paste", held.Value,
            () =>
            {
                Waiting.Remove(box);
                // The box can have been closed with its window while the paste waited, and the person can have moved on
                // (posted the comment, clicked into another box): a paste seconds later into a draft they left is worse
                // than none, so it lands only while the box still has the keyboard.
                if (!box.IsLoaded || !box.IsEnabled || box.IsReadOnly || !box.IsKeyboardFocusWithin)
                {
                    Note("paste dropped: the box no longer has the keyboard");
                    return;
                }
                if (!TookPictures(box)) box.Paste();
            },
            holder =>
            {
                Waiting.Remove(box);
                if (box.IsLoaded) MarkdownBlocks.ShowNoteAt(box, NotPastedNote(holder), PlacementMode.Bottom);
            },
            Holder, Patience);
    }

    // A box's picture taker, given what is on the clipboard: true when the paste held pictures (then they are the box's).
    // A clipboard that cannot be read after all holds none, as before. Over remote desktop that is the other way a paste
    // fails: rdpclip owns the clipboard without holding it open and fetches the content from the far side only when it
    // is read, so the look says free and the read fails. Kept in Last too, so a report tells the two apart.
    static bool TookPictures(TextBoxBase box) =>
        PictureTakers.TryGetValue(box, out var take)
        && Result.Try(Clipboard.GetDataObject)
            .TapError(error => Note($"a paste could not read the clipboard: {error}"))
            .Map(data => data is not null && take(data))
            .GetValueOrDefault(false);

    static bool IsPaste(KeyEventArgs e) =>
        e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control || e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift;

    // Copy and Cut, from the keys or a context menu. Unlike Paste, WPF does not read the clipboard to decide whether they
    // can run (only whether something is selected), so the command itself arrives here and can be held back.
    static void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (replaying || sender is not TextBoxBase box) return;
        if (e.Command != ApplicationCommands.Copy && e.Command != ApplicationCommands.Cut) return;
        var command = (RoutedCommand)e.Command;
        var name = command == ApplicationCommands.Copy ? "copy" : "cut";
        var held = Holder();
        if (held.HasNoValue) return;
        e.Handled = true;
        Wait(name, held.Value,
            () =>
            {
                // As for a paste: a cut seconds later in a box the person has left would delete a selection they moved on from.
                if (!box.IsLoaded || !box.IsKeyboardFocusWithin)
                {
                    Note($"{name} dropped: the box no longer has the keyboard");
                    return;
                }
                replaying = true;
                try { command.Execute(null, box); }
                finally { replaying = false; }
            },
            holder =>
            {
                if (box.IsLoaded) MarkdownBlocks.ShowNoteAt(box, NotCopiedNote(holder), PlacementMode.Bottom);
            },
            Holder, Patience);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool OpenClipboard(nint newOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    static extern nint GetOpenClipboardWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
