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
// "Pieces" (VoiceButton). The four boxes (the bar's add box, the tasks panel's add box, the subtask box and the comment
// box, the manager's included) each keep one of these and build its pieces into their own layout:
//
//   MicFace   the round outline with a microphone drawn in it; the box wraps it in its own kind of button (the bar's
//             TaskButton, the panel's Flat), which calls Toggle. Red while listening.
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
// the box's text input drops the carriage return a Ctrl+M can type in a box that accepts returns.
//
// THE STATE OUTLIVES THE BOX. The tasks panel rebuilds its comment boxes on every redraw (a session changing its status
// line is enough), so the panel keeps one VoiceNote per task, like its drafts, and Bind hands it each new box: a
// recording or a transcription in progress carries on, and its words land in whichever box is current when they are
// ready. Pieces built for an old box stop listening at the next Bind. Words ready while no box is bound wait and go into
// the next one.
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

    internal const string Tooltip = "Speak a note (Ctrl+M). Enter or the microphone again stops, Esc throws it away. The words go in at the caret";

    readonly Action? beforeStart;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly Subject<Unit> changed = new();
    readonly Subject<Unit> rebound = new();
    readonly Subject<float> levels = new();
    readonly List<PendingRecording> pending = [];
    readonly Stopwatch clock = new();

    Phase phase = Phase.Idle;
    double downloaded;
    int generation;
    Recorder? recorder;
    IDisposable? levelFeed;
    CancellationTokenSource? writing;
    TextBox? box;
    Action<bool>? markListening;
    string? unplaced;
    (string Text, bool Error, bool Privacy)? said;

    /// <param name="beforeStart">Runs on a press that starts a note, before anything else: the bar opens its box for typing
    /// there (BeginTyping), so the words have an open box to land in and the keyboard goes back where it came from.</param>
    public VoiceNote(Action? beforeStart = null) => this.beforeStart = beforeStart;

    /// <summary>The recordings waiting to go with the task or comment.</summary>
    public IReadOnlyList<PendingRecording> Pending => pending;

    /// <summary>Whether the microphone is listening (for the tests and the boxes' own checks).</summary>
    public bool Listening => phase is Phase.Listening;

    /// <summary>
    /// The box the words go into from now on. <paramref name="mark"/> paints the box's edge red while listening (true) and
    /// back (false); each box knows its own edge. Pieces built for the previous box stop following this note.
    /// </summary>
    public void Bind(TextBox target, Action<bool>? mark = null)
    {
        rebound.OnNext(Unit.Default);
        box = target;
        markListening = mark;
        // A Ctrl+M can reach a box that accepts returns as a typed carriage return (ASCII 13 is Ctrl+M); it is never
        // text the user meant (see KEYS FIRST).
        target.PreviewTextInput += (_, e) =>
        {
            if (e.Text == "\r" && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) e.Handled = true;
        };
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
        switch (phase)
        {
            case Phase.Listening when enter:
                Stop();
                return true;
            case Phase.Listening or Phase.Starting when escape:
                Discard();
                return true;
            case Phase.Starting when enter:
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
        recorder?.Discard();
        writing?.Cancel();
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

    // --- the flow -----------------------------------------------------------------------------------------------------

    void Start()
    {
        beforeStart?.Invoke();
        said = null;
        if (SpeechModel.Downloading) Download();
        else if (!SpeechModel.IsPresent(VoiceNotes.ModelsDir)) Show(Phase.Asking);
        else _ = Listen();
    }

    async void Download()
    {
        var at = generation;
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
        Show(Phase.Idle);
    }

    async Task Listen()
    {
        var at = generation;
        Show(Phase.Starting);
        var started = await Recorder.Start();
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
        recorder = started.Value;
        clock.Restart();
        levelFeed = recorder.Levels
            .Sample(TimeSpan.FromMilliseconds(60))
            .ObserveOn(new SynchronizationContextScheduler(new DispatcherSynchronizationContext(dispatcher)))
            .Subscribe(levels.OnNext);
        Show(Phase.Listening);
        var captured = await recorder.Finished;
        levelFeed.Dispose();
        recorder = null;
        if (at != generation) return;
        if (captured.IsFailure)
        {
            said = (captured.Error, true, false);
            Show(Phase.Idle);
            return;
        }
        await Write(captured.Value, at);
    }

    void Stop()
    {
        recorder?.Stop();
        Show(Phase.Writing);
    }

    void Discard()
    {
        generation++;
        recorder?.Discard();
        Show(Phase.Idle);
    }

    // The recording is kept (Keep recordings on) and turned into words, both off the UI thread.
    async Task Write(Captured captured, int at)
    {
        Show(Phase.Writing);
        if (captured.Duration < TimeSpan.FromSeconds(0.5))
        {
            said = ("That was too short to hear anything.", true, false);
            Show(Phase.Idle);
            return;
        }
        var (language, keep) = VoiceNotes.Settings();
        if (keep)
        {
            var kept = await Task.Run(() => VoiceNotes.Keep(captured));
            if (at != generation)
            {
                if (kept.IsSuccess) VoiceNotes.Forget([kept.Value]);
                return;
            }
            if (kept.IsSuccess) pending.Add(kept.Value);
            else ClickTrace.Write($"voice: {kept.Error}");
            Changed();
        }
        writing = new CancellationTokenSource();
        var words = await VoiceNotes.Words(captured.Samples, language, writing.Token);
        if (at != generation) return;
        said = words.IsFailure ? (words.Error, true, false)
            : words.Value.Length == 0 ? ("No words were heard.", true, false)
            : null;
        if (words.IsSuccess && words.Value.Length > 0) Put(words.Value);
        Show(Phase.Idle);
    }

    // The words at the caret of the box bound now, or kept for the next one (THE STATE OUTLIVES THE BOX).
    void Put(string words)
    {
        if (box is null)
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
    public FrameworkElement MicFace(VoiceLook look)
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
        return ring;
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
                Phase.Writing => Row(Spinner(look), Words("Writing it down…", look.DimInk, look)),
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
        return Row(dot, time, meter, Words("Enter stops, Esc throws it away", look.DimInk, look));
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
