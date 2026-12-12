using System.Diagnostics;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.Windows.Shapes.Path;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Deskbar.Core.Voice;
using Deskbar.Windows.Voice;

namespace Deskbar.App.Voice;

/// <summary>The colours and sizes of the box a microphone sits beside, so its pieces match the bar or the panel.</summary>
/// <param name="Ink">Text and the glyph at rest.</param>
/// <param name="DimInk">Hints, and the glyph while busy.</param>
/// <param name="Edge">The microphone's round outline, and a chip's edge.</param>
/// <param name="FontSize">The line under the box.</param>
/// <param name="Size">The microphone's diameter, in DIP.</param>
sealed record VoiceLook(Brush Ink, Brush DimInk, Brush Edge, double FontSize, double Size);

// ONE TEXT BOX'S MICROPHONE. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "What the user sees" and
// "Pieces" (VoiceButton). The boxes (the bar's add box, the new-task window, the subtask box and the comment box, the
// manager's included) each keep one of these and build its pieces into their own layout:
//
//   MicFace   the round outline with a microphone drawn in it; the box wraps it in its own kind of button (the bar's
//             TaskButton, the panel's Flat), which calls Toggle. Red while listening. Its right-click menu picks the
//             microphone (Deskbar task 7387962b), the same setting as Manage's Microphone box.
//   Line      the line under the box: the download question and its progress, "Opening the microphone", the listening
//             row (pulsing dot, clock, level meter), the spinner while the words are made, and any problem.
//   Chips     the recordings waiting to go with the task or comment, each a play chip with its x.
//
// THE STATES. Idle; Asking (no model yet: "Download the speech model (190 MB)?"); Downloading; Starting (the microphone
// opens off the UI thread, Recorder.Start); Listening; Writing (the recording is saved, if kept, and turned into words
// off the UI thread). Ctrl+M or the microphone starts from Idle; while listening, Enter or the microphone stops and keeps
// the words, Esc throws the recording away, and five minutes stops it (Recorder.Longest). Nothing is posted or added by
// itself: the words land at the caret and the box's own Enter does what it always did.
//
// KEYS FIRST. Each box's own key handler calls Key before doing anything else, so while listening its Enter stops the
// recording instead of adding the task or posting the comment, and its Esc throws the recording away instead of
// emptying the box. Ctrl+M is unbound everywhere else in Deskbar; handled here, it never reaches the box, and a guard on
// the box's text input drops the carriage return a Ctrl+M can type in a box that accepts returns (only while M is down,
// so Ctrl+Enter's own return still reaches a box that wants it). While the words are being made, Enter is swallowed (an
// add or post then would go without the words, which the box's reset would drop) and Esc throws the note away.
//
// A RECORDING WAITS ONLY WITH ITS WORDS. A kept recording joins Pending when its words land (or when no words could be
// made, so it is not lost, and the line says so), never before: while it was being written down, a post could otherwise
// carry the recording alone. A note in which no words were heard keeps nothing.
//
// A BOX THAT GOES AWAY STOPS THE MICROPHONE. A box unloaded or hidden (its thread folded, the Inbox page left, the panel hidden, the
// bar's add row torn down) and not followed by a Bind within a dispatcher tick (a redraw binds its new box before the
// old one unloads, and a box moved in the tree is loaded again by then) stops the recording rather than leaving the
// microphone on unseen for up to five minutes. It STOPS rather than discards: the words are made and go into the box if
// it is still in the tree (a hidden panel's box), or wait (unplaced) for the next box bound to this note or for this box
// to be loaded again. The comment boxes' notes live per task across redraws, so the words reach that
// task's box when its thread opens again; the bar's add box's note is reset by its own Esc or add, as before. The
// new-task window's note goes into its draft on a close (AddTaskDraft), so the words reach the window's next open.
//
// THE STATE OUTLIVES THE BOX. The tasks panel rebuilds its comment boxes on every redraw (a session changing its status
// line is enough), so the panel keeps one VoiceNote per task, like its drafts, and Bind hands it each new box: a
// recording or a transcription in progress carries on, and its words land in whichever box is current when they are
// ready. Pieces built for an old box stop listening at the next Bind. Words ready while no box is bound wait and go into
// the next one.
//
// SCREENSHOTS WHILE SPEAKING (Deskbar task 7387962b, ScreenSnip's header). While listening, the camera in the listening
// line or Ctrl+Shift+M opens ScreenSnip: the user marks an area and gets a picture of both screens with it outlined. The
// pictures taken during a recording are held with it and go to the box's own waiting pictures (the box hands over how,
// as `takePictures`) when the words land, the way a paste puts them there. A note whose words could not be made still
// hands them over, as its recording waits too; a note thrown away, too short, silent or with no words heard keeps none.
// An overlay still open when the recording stops or is thrown away is taken down without a picture, and Esc with one
// open cancels the snip, not the recording. A box that passes no `takePictures` gets no camera.
//
// LIVE WORDS (Deskbar task b735ed8c; the rules and the reasons are VoicePreview's header in Core). While listening,
// Preview runs Whisper on the recording so far about every two seconds and the listening line shows the draft under its
// clock, dim and italic. The draft goes the moment listening ends (stopped, thrown away, reset): the final pass writes
// the box's words as before. The draft has its own feed (drafts), not Changed, so a new draft does not rebuild the
// listening row and restart its pulsing dot. A pass still running when listening ends is cancelled (how far that reaches
// into whisper.cpp is in VoicePreview's header).
//
// GENERATIONS. Reset (the box emptied by Esc or an add) and Discard bump a counter; every await checks it afterwards, so a
// recording or transcription that finishes after the user moved on changes nothing.
sealed class VoiceNote
{
    enum Phase { Idle, Asking, Downloading, Starting, Listening, Writing }

    // The microphone glyph, drawn on a 12 by 12 grid: a capsule, the cradle under it, and the stand.
    static readonly Geometry MicGeometry = Frozen(Geometry.Parse(
        "M 4.25,2.25 A 1.75,1.75 0 0 1 7.75,2.25 L 7.75,5.75 A 1.75,1.75 0 0 1 4.25,5.75 Z "
        + "M 2.25,5.25 A 3.75,3.75 0 0 0 9.75,5.25 M 6,9 L 6,11 M 4,11 L 8,11"));

    // A quarter arc for the "writing it down" spinner.
    static readonly Geometry SpinnerGeometry = Frozen(Geometry.Parse("M 5,0.75 A 4.25,4.25 0 0 1 9.25,5"));

    internal const string Tooltip = "Speak a note (Ctrl+M). Enter or the microphone again stops, Esc throws it away. The words go in at the caret. Right-click picks the microphone";

    readonly Action? beforeStart;
    readonly Action<IReadOnlyList<TaskImageFiles.Pending>>? takePictures;
    readonly List<TaskImageFiles.Pending> shots = [];
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly Subject<Unit> changed = new();
    readonly Subject<Unit> rebound = new();
    readonly Subject<float> levels = new();
    readonly Subject<string> drafts = new();
    readonly List<PendingRecording> pending = [];
    readonly Stopwatch clock = new();
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, VoiceNote> hooked = new();

    Phase phase = Phase.Idle;
    double downloaded;
    int generation;
    Recorder? recorder;
    IDisposable? levelFeed;
    CancellationTokenSource? writing;
    // The live words (LIVE WORDS): the draft shown now, and the passes' stop for the note being recorded.
    string draft = "";
    CancellationTokenSource? previewing;
    TextBox? box;
    Action<bool>? markListening;
    string? unplaced;
    string? heardFrom;
    (string Text, bool Error, bool Privacy)? said;
    // Which engine is writing the note down now (NoteWriter's reports), for the line: Gemini takes longer and says so.
    VoiceEngine writer = VoiceEngine.Whisper;

    /// <param name="beforeStart">Runs on a press that starts a note, before anything else: the bar opens its box for typing
    /// there (BeginTyping), so the words have an open box to land in and the keyboard goes back where it came from.</param>
    /// <param name="takePictures">Puts screenshots taken while speaking among the box's waiting pictures (see SCREENSHOTS
    /// WHILE SPEAKING); null for a box that takes no pictures.</param>
    public VoiceNote(Action? beforeStart = null, Action<IReadOnlyList<TaskImageFiles.Pending>>? takePictures = null)
    {
        this.beforeStart = beforeStart;
        this.takePictures = takePictures;
    }

    /// <summary>The recordings waiting to go with the task or comment.</summary>
    public IReadOnlyList<PendingRecording> Pending => pending;

    /// <summary>Whether the microphone is listening (for the tests and the boxes' own checks).</summary>
    public bool Listening => phase is Phase.Listening;

    /// <summary>
    /// Whether a note is under way: the microphone opening, listening, or its words being made. The new-task window adds
    /// nothing then and keeps the note bound to the box it began in.
    /// </summary>
    public bool Busy => phase is Phase.Starting or Phase.Listening or Phase.Writing;

    /// <summary>
    /// Whether dropping this note loses nothing: at rest, nothing waiting, no words parked, and no box on screen whose
    /// pieces follow it. The panel prunes its per-task notes by this.
    /// </summary>
    public bool Spent => phase is Phase.Idle && pending.Count == 0 && unplaced is null && box is not { IsLoaded: true };

    /// <summary>
    /// Whether the line under the box holds a message (a problem, or news such as the model being ready), which the box's
    /// next Esc takes away (Key) without using the key up.
    /// </summary>
    public bool Says => said is not null;

    /// <summary>
    /// Whether words are made and wait for a box (THE STATE OUTLIVES THE BOX): they go into the box bound now as soon as it
    /// is loaded, or into the next one bound.
    /// </summary>
    public bool WordsWaiting => unplaced is not null;

    /// <summary>
    /// Every change of the note, its state, its line or its recordings, as its own pieces follow them: for a box's owner
    /// that shows something of its own while a note is under way (the new-task window's problem line).
    /// </summary>
    public IObservable<Unit> Changes => changed.AsObservable();

    /// <summary>
    /// The box the words go into from now on. <paramref name="mark"/> paints the box's edge red while listening (true) and
    /// back (false); each box knows its own edge. Pieces built for the previous box stop following this note.
    /// </summary>
    public void Bind(TextBox target, Action<bool>? mark = null)
    {
        rebound.OnNext(Unit.Default);
        box = target;
        markListening = mark;
        // Hooked once per box: the bar binds the same box again each time it rebuilds its add row.
        if (!hooked.TryGetValue(target, out _))
        {
            hooked.Add(target, this);
            // A Ctrl+M can reach a box that accepts returns as a typed carriage return (ASCII 13 is Ctrl+M); it is never
            // text the user meant (see KEYS FIRST). Only with M down, so Ctrl+Enter's return still reaches the box.
            target.PreviewTextInput += (_, e) =>
            {
                if (e.Text == "\r" && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Keyboard.IsKeyDown(System.Windows.Input.Key.M))
                    e.Handled = true;
            };
            // See A BOX THAT GOES AWAY STOPS THE MICROPHONE: looked at once the dispatcher has done the rebuild's work.
            // Hidden counts as gone too (the panel hidden keeps its boxes loaded but out of sight).
            target.Unloaded += (_, _) => dispatcher.BeginInvoke(DispatcherPriority.Background, () => Unbound(target));
            target.IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is false) dispatcher.BeginInvoke(DispatcherPriority.Background, () => Unbound(target));
            };
            // Words made while the bound box was out of the tree waited (Put); the same box back in the tree takes them.
            target.Loaded += (_, _) =>
            {
                if (!ReferenceEquals(box, target) || unplaced is not { } words) return;
                unplaced = null;
                Put(words);
            };
        }
        markListening?.Invoke(phase is Phase.Listening);
        if (unplaced is { } words)
        {
            unplaced = null;
            Put(words);
        }
    }

    /// <summary>
    /// A key in the box, offered before the box's own handler (see KEYS FIRST): true when the microphone took it and the
    /// box must not act on it.
    /// </summary>
    public bool Key(Key key, ModifierKeys modifiers)
    {
        if (key == System.Windows.Input.Key.M && modifiers == ModifierKeys.Control)
        {
            Toggle();
            return true;
        }
        var enter = key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Return;
        var escape = key == System.Windows.Input.Key.Escape;
        // A screenshot's overlay never takes the keyboard (ScreenSnip), so its Esc arrives here: it cancels the snip only.
        if (escape && ScreenSnip.Open)
        {
            ScreenSnip.Cancel();
            return true;
        }
        if (key == System.Windows.Input.Key.M && modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && phase is Phase.Listening)
        {
            Snap();
            return true;
        }
        switch (phase)
        {
            case Phase.Listening when enter:
                Stop();
                return true;
            case Phase.Listening or Phase.Starting when escape:
                Discard();
                return true;
            case Phase.Starting or Phase.Writing when enter:
                return true;
            case Phase.Writing when escape:
                Discard();
                return true;
            case Phase.Asking when enter:
                Download();
                return true;
            case Phase.Asking when escape:
                Show(Phase.Idle);
                return true;
            default:
                // A problem shown under the box goes with the box's own Esc.
                if (escape && said is not null) Say(null);
                return false;
        }
    }

    /// <summary>The microphone's press, and Ctrl+M: starts a note from rest, stops one being recorded.</summary>
    public void Toggle()
    {
        if (phase is Phase.Listening) Stop();
        else if (phase is Phase.Idle) Start();
    }

    /// <summary>
    /// The box was emptied (Esc, or the task added): a recording is thrown away, words still being made are dropped, and
    /// the waiting recordings go. A model download carries on (it is shared by every box); the next press joins it.
    /// </summary>
    public void Reset()
    {
        generation++;
        if (ScreenSnip.Open) ScreenSnip.Cancel();
        shots.Clear();
        recorder?.Discard();
        writing?.Cancel();
        EndPreview();
        VoiceNotes.Forget(pending);
        pending.Clear();
        unplaced = null;
        said = null;
        Show(Phase.Idle);
    }

    /// <summary>The task or comment was saved with the recordings copied under it: their temp files go.</summary>
    public void Posted()
    {
        VoiceNotes.Forget(pending);
        pending.Clear();
        Changed();
    }

    /// <summary>For the tests, which have no microphone: a recording waiting under the box, as one with its words joins.</summary>
    internal void Waits(PendingRecording recording)
    {
        pending.Add(recording);
        Changed();
    }

    /// <summary>For the tests, which have no microphone: the note as it is while its words are being made.</summary>
    internal void WritingForTests() => Show(Phase.Writing);

    /// <summary>For the tests, which have no microphone: the note as it is while the microphone opens.</summary>
    internal void StartingForTests() => Show(Phase.Starting);

    /// <summary>A line under the box from the box's owner, in red: why a post was refused, for instance.</summary>
    public void Tell(string problem) => Say((problem, true, false));

    // The box bound last went away and no other was bound (see A BOX THAT GOES AWAY STOPS THE MICROPHONE).
    void Unbound(TextBox gone)
    {
        if (!ReferenceEquals(box, gone) || gone is { IsLoaded: true, IsVisible: true }) return;
        Away();
    }

    /// <summary>
    /// The box's window is closing (see A BOX THAT GOES AWAY STOPS THE MICROPHONE), said at once rather than left to its
    /// box's Unloaded: a recording stops and its words are still made, a microphone still opening is closed, and words
    /// being made carry on.
    /// </summary>
    public void Away()
    {
        if (phase is Phase.Listening) Stop();
        else if (phase is Phase.Starting) Discard();
    }

    // --- the flow -----------------------------------------------------------------------------------------------------

    void Start()
    {
        beforeStart?.Invoke();
        said = null;
        if (SpeechModel.Downloading) Download();
        else if (!SpeechModel.IsPresent(VoiceNotes.ModelsDir)) Show(Phase.Asking);
        else _ = Listen();
    }

    // An async void (a press's handler): everything is caught here, so no failure can reach the dispatcher and end the
    // app; it is told in the line instead.
    async void Download()
    {
        var at = generation;
        try
        {
            downloaded = 0;
            Show(Phase.Downloading);
            var done = await SpeechModel.Download(VoiceNotes.ModelsDir, fraction => dispatcher.BeginInvoke(() =>
            {
                if (at != generation || phase is not Phase.Downloading) return;
                downloaded = fraction;
                Changed();
            }));
            if (at != generation) return;
            said = done.IsSuccess ? ("The speech model is ready. Press the microphone again to speak.", false, false) : (done.Error, true, false);
        }
        catch (Exception e)
        {
            ClickTrace.Write($"voice: the model download failed: {e}");
            if (at != generation) return;
            said = ($"The speech model could not be downloaded: {e.Message}", true, false);
        }
        Show(Phase.Idle);
    }

    async Task Listen()
    {
        var at = generation;
        Show(Phase.Starting);
        shots.Clear();
        var microphone = VoiceNotes.Microphone();
        var started = await Recorder.Start(microphone?.Id, microphone?.Name);
        if (at != generation)
        {
            if (started.IsSuccess) started.Value.Discard();
            return;
        }
        if (started.IsFailure)
        {
            said = (started.Error.Text, true, started.Error.PrivacySwitch);
            Show(Phase.Idle);
            return;
        }
        // Locals, and the fields cleared only while they still name THIS recording: a continuation that resumes after a
        // Discard and a new start must not dispose the newer recording's feed or forget its recorder (the microphone
        // would then stay open, unstoppable, until the five-minute cap).
        var mine = started.Value;
        heardFrom = mine.DeviceName;
        var feed = mine.Levels
            .Sample(TimeSpan.FromMilliseconds(60))
            .ObserveOn(new SynchronizationContextScheduler(new DispatcherSynchronizationContext(dispatcher)))
            .Subscribe(levels.OnNext);
        recorder = mine;
        levelFeed = feed;
        clock.Restart();
        EndPreview();
        var stop = previewing = new CancellationTokenSource();
        Show(Phase.Listening);
        _ = Preview(mine, at, stop.Token);
        var captured = await mine.Finished;
        feed.Dispose();
        // The draft goes with the listening (LIVE WORDS), and only this recording's passes are stopped.
        stop.Cancel();
        if (ReferenceEquals(previewing, stop)) EndPreview();
        if (ReferenceEquals(recorder, mine))
        {
            recorder = null;
            levelFeed = null;
        }
        if (at != generation) return;
        if (captured.IsFailure)
        {
            // The privacy switch can refuse the microphone after the start too (Recorder.Finished), so its line and
            // "Open settings" come from the problem either way.
            said = (captured.Error.Text, true, captured.Error.PrivacySwitch);
            Show(Phase.Idle);
            return;
        }
        // The pictures taken during this recording go with it (a copy: the list is the next recording's from its start).
        await Write(captured.Value, at, [.. shots]);
    }

    void Stop()
    {
        if (ScreenSnip.Open) ScreenSnip.Cancel();
        EndPreview();
        recorder?.Stop();
        Show(Phase.Writing);
    }

    // Esc while starting, listening or writing: the recording and any words being made are thrown away.
    void Discard()
    {
        generation++;
        if (ScreenSnip.Open) ScreenSnip.Cancel();
        shots.Clear();
        recorder?.Discard();
        writing?.Cancel();
        EndPreview();
        Show(Phase.Idle);
    }

    // The live words' passes for one recording (LIVE WORDS; VoicePreview has the rules). Started on the UI thread and
    // resumed on it after each await, so draft and the feed are only touched there. Never throws: a cancelled delay ends
    // it, and a failed pass (the model unreadable, say) ends the drafts for this note quietly, since the final pass will
    // say the same thing in the line where it belongs.
    async Task Preview(Recorder mine, int at, CancellationToken stop)
    {
        try
        {
            var setting = VoiceNotes.Settings().Language;
            var language = VoicePreview.Pinned(setting);
            while (true)
            {
                await Task.Delay(VoicePreview.Every, stop);
                var (samples, peak) = await Task.Run(() =>
                {
                    var tail = mine.SoFar(VoicePreview.Tail);
                    return (tail, tail.Length == 0 ? 0f : tail.Max(Math.Abs));
                }, stop);
                var heard = TimeSpan.FromSeconds(samples.Length / (double)Captured.SampleRate);
                if (!VoicePreview.Worth(heard, peak, language.HasValue)) continue;
                if (language.HasNoValue)
                {
                    var detected = await VoiceNotes.Whisper.Detect(samples, stop);
                    if (detected.IsFailure) return;
                    language = VoicePreview.Detected(detected.Value);
                    ClickTrace.Write($"voice: live words in {language.Value}");
                }
                var words = await VoiceNotes.Whisper.Transcribe(samples, language.Value, stop);
                if (stop.IsCancellationRequested || at != generation || phase is not Phase.Listening) return;
                if (words.IsFailure)
                {
                    ClickTrace.Write($"voice: the live words stopped: {words.Error}");
                    return;
                }
                draft = VoicePreview.Shown(words.Value);
                drafts.OnNext(draft);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            ClickTrace.Write($"voice: the live words failed: {e}");
        }
    }

    // Stops the passes for the note being recorded and takes the draft off the line.
    void EndPreview()
    {
        previewing?.Cancel();
        previewing = null;
        if (draft.Length == 0) return;
        draft = "";
        drafts.OnNext(draft);
    }

    // The camera, or Ctrl+Shift+M, while listening (SCREENSHOTS WHILE SPEAKING). An async void (a press's handler):
    // everything is caught, so nothing reaches the dispatcher. A picture that arrives after this recording ended or was
    // thrown away (the generation moved, or the phase is no longer Listening) is dropped.
    async void Snap()
    {
        if (takePictures is null || phase is not Phase.Listening || ScreenSnip.Open) return;
        var at = generation;
        try
        {
            var taken = await ScreenSnip.Take();
            if (taken.IsFailure) ClickTrace.Write($"voice: {taken.Error}");
            if (at != generation || phase is not Phase.Listening || taken.IsFailure || taken.Value.HasNoValue) return;
            shots.Add(taken.Value.Value);
            Changed();
        }
        catch (Exception e)
        {
            ClickTrace.Write($"voice: the screenshot failed: {e}");
        }
    }

    // The recording is kept (Keep recordings on) and turned into words, both off the UI thread. It joins Pending only
    // with its words, or with the news that none could be made (A RECORDING WAITS ONLY WITH ITS WORDS).
    async Task Write(Captured captured, int at, IReadOnlyList<TaskImageFiles.Pending> pictures)
    {
        Show(Phase.Writing);
        if (captured.Duration < TimeSpan.FromSeconds(0.5))
        {
            said = ("That was too short to hear anything.", true, false);
            Show(Phase.Idle);
            return;
        }
        // A dead input (the wrong microphone, Deskbar task 7387962b) is named as such, with the way out, instead of
        // spending a Whisper pass to report "No words were heard" about a recording of nothing.
        // Measured on the pool: a five-minute note is 4.8 million samples (Peak keeps the answer).
        if (await Task.Run(() => captured.Peak) < Captured.Silence)
        {
            ClickTrace.Write($"voice: silence from {heardFrom} (peak {captured.Peak:0.00000})");
            said = ($"Only silence came from {heardFrom ?? "the microphone"}. Right-click the microphone to pick another one.", true, false);
            Show(Phase.Idle);
            return;
        }
        var (language, keep) = VoiceNotes.Settings();
        var kept = keep ? await Task.Run(() => VoiceNotes.Keep(captured)) : Result.Failure<PendingRecording>("not kept");
        if (keep && kept.IsFailure) ClickTrace.Write($"voice: {kept.Error}");
        if (at != generation)
        {
            if (kept.IsSuccess) VoiceNotes.Forget([kept.Value]);
            return;
        }
        writing = new CancellationTokenSource();
        writer = VoiceEngine.Whisper;
        // Progress made here, on the UI thread, reports back on it: the line follows the engine at work.
        var words = await NoteWriter.Words(captured, language, new Progress<VoiceEngine>(now =>
        {
            if (at != generation || writer == now) return;
            writer = now;
            Changed();
        }), writing.Token);
        if (at != generation)
        {
            if (kept.IsSuccess) VoiceNotes.Forget([kept.Value]);
            return;
        }
        var heard = words.IsSuccess && words.Value.Text.Length > 0;
        // Words: the recording waits with them. No words could be made: it waits anyway, so the note is not lost, and the
        // line says so. Nothing was heard: there is nothing worth keeping.
        if (kept.IsSuccess && (heard || words.IsFailure)) pending.Add(kept.Value);
        else if (kept.IsSuccess) VoiceNotes.Forget([kept.Value]);
        said = words.IsFailure
                ? (kept.IsSuccess ? $"{words.Error} The recording waits under the box." : words.Error, true, false)
            : !heard ? ("No words were heard.", true, false)
            // Whisper stood in for Gemini: the words land, and the line says why (NoteWriter, THE FALLBACK).
            : words.Value.Note is { HasValue: true } note ? (note.Value, false, false)
            : null;
        if (heard) Put(words.Value.Text);
        if ((heard || words.IsFailure) && pictures.Count > 0) takePictures?.Invoke(pictures);
        Show(Phase.Idle);
    }

    // The words at the caret of the box bound now, or kept for the next one (THE STATE OUTLIVES THE BOX).
    void Put(string words)
    {
        // A box out of the tree (A BOX THAT GOES AWAY STOPS THE MICROPHONE) would take the words with it: they wait for
        // the next Bind, or for this box to be loaded again.
        if (box is not { IsLoaded: true })
        {
            unplaced = words;
            return;
        }
        var inserted = VoiceText.InsertAt(box.Text, box.CaretIndex, words);
        box.Text = inserted.Text;
        box.CaretIndex = inserted.Caret;
    }

    void Say((string, bool, bool)? line)
    {
        said = line;
        Changed();
    }

    void Show(Phase next)
    {
        phase = next;
        markListening?.Invoke(phase is Phase.Listening);
        Changed();
    }

    void Changed() => changed.OnNext(Unit.Default);

    // Pieces follow the note until the next Bind (see THE STATE OUTLIVES THE BOX), and once at once.
    IDisposable Follow(Action paint)
    {
        paint();
        return changed.TakeUntil(rebound).Subscribe(_ => paint());
    }

    // --- the pieces ---------------------------------------------------------------------------------------------------

    /// <summary>The microphone's face for the box's own button: a round outline with the glyph, red while listening.</summary>
    /// <param name="newMenu">Makes the empty menu the right-click picker fills; the bar passes one that holds its fade
    /// while open. Left null, a menu at the pointer for the face's own window (OwnMenus.AtPointer).</param>
    public FrameworkElement MicFace(VoiceLook look, Func<ContextMenu>? newMenu = null)
    {
        var glyph = new Path
        {
            Data = MicGeometry,
            StrokeThickness = 1.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stretch = Stretch.Uniform,
            Width = look.Size * 0.55,
            Height = look.Size * 0.55,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var ring = new Border
        {
            Width = look.Size,
            Height = look.Size,
            CornerRadius = new CornerRadius(look.Size / 2),
            BorderThickness = new Thickness(1),
            Background = Brushes.Transparent,
            Child = glyph,
        };
        Follow(() =>
        {
            var hot = phase is Phase.Listening;
            var busy = phase is Phase.Starting or Phase.Writing or Phase.Downloading;
            glyph.Stroke = hot ? VoiceNotes.Red : busy ? look.DimInk : look.Ink;
            ring.BorderBrush = hot ? VoiceNotes.Red : look.Edge;
        });
        // The microphone picker, built afresh on each opening because a microphone plugged in a minute ago belongs on
        // it. Opened by hand on the right button's release, handled, rather than as the face's ContextMenu: the bar's
        // task list handles every ContextMenuOpening that reaches it (so the bar's own menu never opens there), and WPF
        // opens a ContextMenu only when that event comes back unhandled, so the face's menu never showed on the bar. The
        // four boxes wrap the face in four kinds of button; none of them uses the right button.
        ring.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = newMenu?.Invoke() ?? OwnMenus.AtPointer(Window.GetWindow(ring));
            FillMicrophoneMenu(menu);
            menu.IsOpen = true;
        };
        return ring;
    }

    // "Windows default (its name now)" first, then every microphone Windows has, the picked one ticked. A picked
    // microphone that is unplugged is still listed, marked, so the menu says why notes fail. A pick applies to the next
    // note; one being recorded carries on from the microphone it opened.
    static void FillMicrophoneMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var picked = VoiceNotes.Microphone();
        var present = Microphones.List();
        var defaultName = Microphones.DefaultName();
        menu.Items.Add(new MenuItem { Header = new TextBlock { Text = "Record from" }, IsEnabled = false });
        menu.Items.Add(MicrophoneItem(defaultName.HasValue ? $"Windows default ({defaultName.Value})" : "Windows default", null, picked is null));
        present.ToList().ForEach(microphone => menu.Items.Add(MicrophoneItem(microphone.Name, microphone, picked?.Id == microphone.Id)));
        if (picked is not null && present.All(microphone => microphone.Id != picked.Id))
            menu.Items.Add(MicrophoneItem($"{picked.Name} (not connected)", picked, true));
    }

    // A TextBlock header, so an underscore in a device name is not read as an access key.
    static MenuItem MicrophoneItem(string text, Microphone? microphone, bool ticked)
    {
        var item = new MenuItem { Header = new TextBlock { Text = text }, IsChecked = ticked };
        item.Click += (_, _) => VoiceNotes.SetMicrophone(microphone)
            .TapError(e => ClickTrace.Write($"voice: the microphone could not be set: {e}"));
        return item;
    }

    /// <summary>The line under the box (see the header); collapsed while there is nothing to say.</summary>
    public FrameworkElement Line(VoiceLook look)
    {
        var host = new Border { Tag = "voice-line", Margin = new Thickness(2, 3, 0, 0), Visibility = Visibility.Collapsed };
        DispatcherTimer? ticking = null;
        Follow(() =>
        {
            ticking?.Stop();
            ticking = null;
            host.Child = phase switch
            {
                Phase.Asking => Row(
                    Words($"Download the speech model ({SpeechModel.SizeText})? ", look.Ink, look),
                    Link("Download", look, Download),
                    Words("  ", look.Ink, look),
                    Link("Cancel", look, () => Show(Phase.Idle))),
                Phase.Downloading => Row(Words($"Downloading the speech model… {downloaded:0%}", look.DimInk, look), Bar(downloaded, look)),
                Phase.Starting => Row(Words("Opening the microphone…", look.DimInk, look)),
                Phase.Listening => ListeningRow(look, out ticking),
                Phase.Writing => Row(Spinner(look), Words(writer == VoiceEngine.Gemini ? "Gemini is writing it down…" : "Writing it down…", look.DimInk, look)),
                _ when said is { } line => line.Privacy
                    ? Row(Words(line.Text + " ", line.Error ? VoiceNotes.Red : look.DimInk, look), Link("Open settings", look, OpenPrivacy))
                    : Row(Words(line.Text, line.Error ? VoiceNotes.Red : look.DimInk, look)),
                _ => null,
            };
            host.Visibility = host.Child is null ? Visibility.Collapsed : Visibility.Visible;
        });
        // A line left behind by a rebuilt box stops its clock with the next Bind.
        rebound.Take(1).Subscribe(_ => ticking?.Stop());
        return host;
    }

    /// <summary>The recordings waiting to go with the task or comment, each a play chip with its x.</summary>
    public FrameworkElement Chips(VoiceLook look)
    {
        var row = new WrapPanel { Tag = "voice-chips", Margin = new Thickness(0, 3, 0, 0), Visibility = Visibility.Collapsed };
        Follow(() =>
        {
            row.Children.Clear();
            pending.ToList().ForEach(recording => row.Children.Add(Chip(recording, look)));
            row.Visibility = pending.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        });
        return row;
    }

    FrameworkElement Chip(PendingRecording recording, VoiceLook look)
    {
        var cross = Link("✕", look, () =>
        {
            pending.Remove(recording);
            VoiceNotes.Forget([recording]);
            Changed();
        });
        cross.ToolTip = "Take this recording out";
        AutomationProperties.SetName(cross, "Remove recording");
        return VoicePlayChip.Of(recording.File, $"Recording {TaskAudio.ClockOf(recording.Duration)}", look, cross);
    }

    // Listening: a pulsing red dot, the clock, a level meter fed by the recorder's levels, and the keys' hint.
    FrameworkElement ListeningRow(VoiceLook look, out DispatcherTimer ticking)
    {
        var dot = new Ellipse { Width = 7, Height = 7, Fill = VoiceNotes.Red, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(600)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        var time = Words("0:00", look.Ink, look);
        var level = new ScaleTransform(0, 1);
        var meter = new Border
        {
            Width = 44,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = look.Edge,
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border { Background = VoiceNotes.Red, CornerRadius = new CornerRadius(2), RenderTransform = level },
        };
        // The levels follow the note until the next Bind or the end of listening.
        levels.TakeUntil(rebound).TakeUntil(changed).Subscribe(value => level.ScaleX = Math.Min(1, value * 1.6));
        ticking = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
            time.Text = TaskAudio.ClockOf(clock.Elapsed), dispatcher);
        ticking.Start();
        // The camera (SCREENSHOTS WHILE SPEAKING), with the count of pictures taken so far, for a box that takes pictures.
        if (takePictures is null) return WithDraft(Row(dot, time, meter, Words("Enter stops, Esc throws it away", look.DimInk, look)), look);
        var camera = Link(shots.Count == 0 ? "Screenshot" : $"Screenshot ({shots.Count})", look, Snap);
        camera.ToolTip = "Mark an area on your screens: it is outlined on a picture of both screens that goes with the words (Ctrl+Shift+M)";
        return WithDraft(Row(dot, time, meter, camera, Words("   Enter stops, Esc throws it away", look.DimInk, look)), look);
    }

    // The listening row with the live words under it (LIVE WORDS): a dim, italic block with a hairline at its left, as in
    // the mockup, collapsed until there is a draft. It follows the drafts until the row is rebuilt or the box rebound.
    FrameworkElement WithDraft(FrameworkElement row, VoiceLook look)
    {
        var words = Words(draft, look.DimInk, look);
        words.FontStyle = FontStyles.Italic;
        words.Tag = "voice-draft";
        var block = new Border
        {
            BorderBrush = look.Edge,
            BorderThickness = new Thickness(1.5, 0, 0, 0),
            Padding = new Thickness(6, 0, 0, 0),
            Margin = new Thickness(0, 3, 0, 0),
            Child = words,
        };
        void Paint(string text)
        {
            words.Text = text;
            block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        Paint(draft);
        drafts.TakeUntil(rebound).TakeUntil(changed).Subscribe(Paint);
        var panel = new StackPanel();
        panel.Children.Add(row);
        panel.Children.Add(block);
        return panel;
    }

    static FrameworkElement Spinner(VoiceLook look)
    {
        var turn = new RotateTransform(0, 5, 5);
        var arc = new Path
        {
            Data = SpinnerGeometry,
            Stroke = look.Ink,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 10,
            Height = 10,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = turn,
        };
        turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
        return arc;
    }

    static FrameworkElement Bar(double fraction, VoiceLook look) => new Border
    {
        Width = 60,
        Height = 3,
        CornerRadius = new CornerRadius(1.5),
        Background = look.Edge,
        Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new Border { Background = look.Ink, CornerRadius = new CornerRadius(1.5), RenderTransform = new ScaleTransform(fraction, 1) },
    };

    static FrameworkElement Row(params FrameworkElement[] children)
    {
        var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        children.ToList().ForEach(child => row.Children.Add(child));
        return row;
    }

    static TextBlock Words(string text, Brush ink, VoiceLook look) => new()
    {
        Text = text,
        Foreground = ink,
        FontSize = look.FontSize,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // A word that acts on a press, drawn as a link. Never focusable: a press on it must not take the keyboard from the box
    // (the bar's box ends typing when it loses it).
    internal static Button Link(string text, VoiceLook look, Action press)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, Foreground = look.Ink, FontSize = look.FontSize, TextDecorations = text.Length > 1 ? TextDecorations.Underline : null },
            Template = BareTemplate,
            Focusable = false,
            Cursor = Cursors.Hand,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, e) =>
        {
            e.Handled = true;
            press();
        };
        return button;
    }

    // Windows' microphone privacy page, where "Let desktop apps access your microphone" is.
    static void OpenPrivacy() =>
        Result.Try(() => Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true }))
            .TapError(e => ClickTrace.Write($"voice: the privacy page did not open: {e}"));

    internal static readonly ControlTemplate BareTemplate = MakeBareTemplate();

    static ControlTemplate MakeBareTemplate()
    {
        var template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        template.Seal();
        return template;
    }

    static Geometry Frozen(Geometry geometry)
    {
        geometry.Freeze();
        return geometry;
    }
}
