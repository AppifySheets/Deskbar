using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.App.Voice;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

/// <summary>
/// What the new-task window held when it was closed with something written in it (Esc or its ×): kept by TasksBoard for
/// this run of the app only, never on disk, and shown again by the next open. Discard and a successful add drop it.
/// <paramref name="Voice"/> is the window's voice note, with its waiting recordings and any words still being made.
/// <paramref name="TargetPicked"/>: the workspace was picked by hand, so it stays; otherwise the next open follows the
/// workspace in front. <paramref name="VoiceInDescription"/>: the note was bound to the description, so words still
/// being made land there at the next open, not in the title. <paramref name="OnThisPc"/>: the "On this PC" box was
/// ticked (Deskbar task 9f8b98d0).
/// </summary>
internal sealed record AddTaskDraft(string Title, string Description, IReadOnlyList<TaskImageFiles.Pending> Pictures,
    Quadrant Quadrant, TaskPlaceChoice? Target, VoiceNote? Voice = null, bool TargetPicked = false,
    bool VoiceInDescription = false, bool OnThisPc = false);

// A NEW TASK IN A WINDOW OF ITS OWN (the tasks panel's "+ New", "+ Add" and Shift+N; the owner of the task: "a real window
// for longer, multi-step tasks: title, description, pictures"). The XAML's header says what it looks like.
//
// WHO DRIVES IT. TasksBoard makes one at a time (OpenAddTask), hands it the panel's own TasksWindowActions, the workspaces
// for the chip's menu and where the task goes unless Petre picks another, and keeps the draft it leaves behind. The add
// goes through the panel's AddNote or AddNoteAndStartClaude, the same calls the panel's add box made, so the new task is
// picked, glows and is scrolled to (or Claude starts on it in the background) exactly as before. No new way to make a
// task: TaskService.AddNote with a `describe` that writes the pictures under the new task's id, as the add box did.
//
// NOTHING IS LOST BY A CLOSE. Esc or the × with anything written keeps the title, the description, the pictures, the
// flags and the workspace in TasksBoard's memory, and the next open shows them again. Discard and an add clear it. A
// workspace kept is one picked by hand; one that was only the default follows the workspace in front at the next open.
//
// THE FLAGS READ WITHOUT COLOUR: a flag that is on says so with a tick before its word and a filled button, never by
// colour alone.
//
// A VOICE NOTE (Voice\VoiceNote.cs, as the bar's add box has one). The microphone sits in the card's foot after "Add
// picture…"; Ctrl+M starts and stops it, and while it listens Enter stops it and Esc throws the recording away (the window
// stays open). The words go in at the caret of the box that had the keyboard last, the title or the description: the
// note is bound to a box when it takes the keyboard, never while a note is under way (VoiceNote.Busy), so the words land
// where the note began. The line (the clock while listening, "Writing it down…") sits in the card under the description
// and its Preview alike, the recordings after the pictures, and the card's edge turns red while it listens. Nothing is
// added while a note is under way: an add button then says so on the problem line, which goes as soon as the note is
// over, however it ends (VoiceNote.Changes). An add saves the recordings under the new task after the pictures' lines
// (VoiceNotes.Attach); a recording alone is not a task. A close keeps the note in the draft, waiting recordings and words
// still coming too, with the box it was bound to; it stops a microphone still listening and closes one still opening
// (VoiceNote.Away). Discard and an add reset it. The Preview is drawn again whenever the description changes, so words
// that land in the description while it is hidden show there (Write is where the note's words go in; pressing Preview
// while the description listens hides its box, which stops the recording, and the words then show in the Preview).
public partial class AddTaskWindow : Window
{
    // UI Automation sees this window and nothing inside it, as the task window (QuietAutomation.cs).
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new QuietWindowPeer(this);

    // The task window's colours (TaskDetailWindow), so the two read as one family.
    static readonly Brush Ink = Frozen(0xFF, 0xE6, 0xE6, 0xE6);
    static readonly Brush HeaderInk = Frozen(0xFF, 0x8B, 0x8F, 0x99);
    static readonly Brush ButtonFill = Frozen(0xFF, 0x2A, 0x2C, 0x33);
    static readonly Brush PrimaryFill = Frozen(0xFF, 0x4F, 0x8C, 0xFF);
    static readonly Brush ThreadEdge = Frozen(0xFF, 0x33, 0x35, 0x3C);
    static readonly Brush FlagOnFill = Frozen(0xFF, 0x3A, 0x3D, 0x46);
    static readonly Brush FlagOnEdge = Frozen(0xFF, 0xE6, 0xE6, 0xE6);

    /// <summary>The corner radius of a flat button (the XAML's templates read it): pills 15, buttons 8, a segment 6.</summary>
    internal static readonly DependencyProperty RadiusProperty =
        DependencyProperty.RegisterAttached("Radius", typeof(CornerRadius), typeof(AddTaskWindow), new FrameworkPropertyMetadata(new CornerRadius(4)));

    internal static CornerRadius GetRadius(DependencyObject element) => (CornerRadius)element.GetValue(RadiusProperty);

    internal static void SetRadius(DependencyObject element, CornerRadius value) => element.SetValue(RadiusProperty, value);

    /// <summary>The buttons' names, for automation and the tests.</summary>
    internal const string AddAsNoteText = "Add as a note";
    internal const string AddAndStartClaudeText = "Add and start Claude";
    internal const string DiscardText = "Discard";
    internal const string AddPictureText = "Add picture…";
    internal const string WriteText = "Write";
    internal const string PreviewText = "Preview";
    internal const string ImportantText = "Add as important";
    internal const string UrgentText = "Add as urgent";
    internal const string WorkspaceChipText = "Add to workspace";
    internal const string SpeakText = "Speak a note";
    internal const string OnThisPcText = "On this PC";

    /// <summary>What the problem line says when Shift+Enter finds nothing to add.</summary>
    internal const string WriteTitleFirstText = "Write a title first.";

    /// <summary>What the problem line says when an add button is pressed while a voice note is under way.</summary>
    internal const string VoiceBusyText = "A voice note is still under way. Add the task when its words are in.";

    readonly List<TaskImageFiles.Pending> pictures = [];
    Quadrant quadrant = Quadrant.IV;
    TaskPlaceChoice? target;
    // Whether the workspace was picked from the chip's menu. One that was not is only the default, and follows the
    // workspace in front at the next open (FollowDefault, and Start with a draft), as the bar's box does (task 701c71a8).
    bool targetPicked;
    // Whether Claude can start on a new task on `target` (CanStartClaude), judged when the workspace is set, when the
    // window is activated and once more at an add, not at every keystroke: the App's rule looks for the folders a task
    // there would start in.
    bool claudeStarts;
    // Set by Discard and by an add: the close that follows leaves no draft behind.
    bool cleared;
    // THE "ON THIS PC" BOX (Deskbar task 9f8b98d0; Petre: "give me a checkbox for starting a job on this pc"). With a
    // server paired, a start goes to a server first; ticked, "Add and start Claude" pins the new task to this PC first
    // (TasksBoard.AddNoteAndStartClaude), so its sessions start here. Off by default at every fresh open, because
    // servers-first is the rule he chose; a draft keeps it. Shown only beside "Add and start Claude" and only while a
    // server is paired (StartHereOffered); "Add as a note" never pins: the box is about starting.
    bool onThisPc;

    // The microphone's outline on the window's dark card, as in the tasks panel.
    static readonly Brush MicEdge = Frozen(0xFF, 0x5A, 0x5D, 0x66);
    static VoiceLook WindowVoiceLook => new(Ink, HeaderInk, MicEdge, 11.5, 20);

    // The voice note (see the header), the box it is bound to, the box that had the keyboard last, and the microphone.
    VoiceNote voice = new();
    TextBox? voiceBox;
    TextBox lastBox;
    readonly Button micButton;
    // The window's watch on the note, for the problem line (WatchVoice); the note outlives the window in the draft.
    IDisposable? voiceWatch;

    public AddTaskWindow()
    {
        InitializeComponent();
        lastBox = TitleBox;
        TitleBox.TextChanged += (_, _) =>
        {
            TitlePlaceholder.Visibility = TitleBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Edited();
            PaintAddButtons();
        };
        DescriptionBox.TextChanged += (_, _) =>
        {
            DescriptionPlaceholder.Visibility = DescriptionBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Edited();
            if (Previewing) DrawPreview();
        };
        // A paste of several lines into the title: the first is the title, the rest the description (PasteIntoTitle).
        DataObject.AddPastingHandler(TitleBox, PasteIntoTitle);
        // Ctrl+V and drops of pictures on either box wait under the description, as in the task window's editor.
        PicturePaste.Take(TitleBox, PastePictures);
        PicturePaste.Take(DescriptionBox, PastePictures);
        PreviewKeyDown += (_, e) => e.Handled = Press(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers, e.IsRepeat);
        TabsEnd.Children.Add(Make(AddPictureText, AddPictureText, PickPictures, Look.Quiet, tip: "Add a picture from a file (or paste one with Ctrl+V)"));
        micButton = Make(new Border(), SpeakText, Speak, Look.Quiet, tip: VoiceNote.Tooltip);
        micButton.Tag = TasksWindow.MicTag;
        micButton.Padding = new Thickness(4, 0, 4, 0);
        micButton.Margin = new Thickness(4, 0, 0, 0);
        TabsEnd.Children.Add(micButton);
        TitleBox.GotFocus += (_, _) => Follow(TitleBox);
        DescriptionBox.GotFocus += (_, _) => Follow(DescriptionBox);
        BindVoice(TitleBox);
        WatchVoice();
        // Sessions turned off, Claude Code removed or a folder added while the window was behind another: judged again.
        Activated += (_, _) => RejudgeClaude();
        FootStart.Children.Add(Make(DiscardText, DiscardText, Discard, Look.Secondary, tip: "Close and forget what is written here"));
        PaintAddButtons();
        ShowMarkdown(true);
        // The keyboard starts in the title: set as the window's focused element, so it lands there once the window is active.
        FocusManager.SetFocusedElement(this, TitleBox);
    }

    /// <summary>Every add goes through these, the panel's own (TasksBoard hands them in).</summary>
    internal TasksWindowActions? Actions { get; set; }

    /// <summary>
    /// The workspaces the chip's menu offers (WorkspaceChipMenu's entries), as they are when read; set by TasksBoard. Read
    /// at the open, when the menu opens and at an add, so a workspace renamed or removed while the window is open shows
    /// as it is now.
    /// </summary>
    internal Func<IReadOnlyList<WorkspaceChipMenu.Entry>> Places { get; set; } = () => [];

    /// <summary>
    /// The window is closing: the draft to keep (something was written and it was not added or discarded), or null.
    /// TasksBoard lets go of the window and keeps the draft.
    /// </summary>
    internal Action<AddTaskDraft?>? Leaving { get; set; }

    // Pictures are saved under the app's state folder; a click on a waiting one enlarges it (PictureViewer). Seams, as in
    // the panel, so the tests use a scratch folder and record the click.
    internal string StateDir { get; init; } = AppPaths.NewStateDir;

    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    internal Action<byte[]> OpenPendingImage { get; init; } = PictureViewer.Show;

    /// <summary>"Add picture…": the files Petre picks (an open-file dialog); a seam so the tests pick without a dialog.</summary>
    internal Func<IReadOnlyList<string>> PickPictureFiles { get; set; } = AskForPictureFiles;

    /// <summary>For the tests only, as the panel's Quiet: never activates itself and opens off every screen.</summary>
    internal bool Quiet { get; init; }

    /// <summary>The window's handle, made if it is not yet.</summary>
    internal nint EnsureHandle() => new WindowInteropHelper(this).EnsureHandle();

    // --- for the tests -----------------------------------------------------------------------------------------------

    // (TitleBox and DescriptionBox, the XAML's, are internal too.)
    internal IReadOnlyList<TaskImageFiles.Pending> WaitingPictures => pictures;
    internal Quadrant QuadrantChosen => quadrant;
    internal TaskPlaceChoice? Target => target;
    internal bool TargetPicked => targetPicked;
    internal bool CanAdd => TitleBox.Text.Trim().Length > 0 || pictures.Count > 0;
    internal bool Previewing => PreviewField.Visibility == Visibility.Visible;
    internal string? Problem => ProblemText.Visibility == Visibility.Visible ? ProblemText.Text : null;
    internal VoiceNote Voice => voice;
    internal TextBox? VoiceBox => voiceBox;

    // --- showing -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fills the window before its first show: where the task goes and its flags (the panel's defaults), or the draft a
    /// close left behind, whose workspace counts only when it was picked by hand and still exists.
    /// </summary>
    internal void Start(TaskPlaceChoice defaultTarget, Quadrant defaultQuadrant, AddTaskDraft? draft)
    {
        var kept = draft is { TargetPicked: true, Target: { } picked } ? AsNow(picked) : null;
        target = kept ?? defaultTarget;
        targetPicked = kept is not null;
        JudgeClaude();
        quadrant = draft?.Quadrant ?? defaultQuadrant;
        onThisPc = draft?.OnThisPc ?? false;
        TitleBox.Text = draft?.Title ?? "";
        DescriptionBox.Text = draft?.Description ?? "";
        pictures.Clear();
        if (draft is not null) pictures.AddRange(draft.Pictures);
        TitleBox.CaretIndex = TitleBox.Text.Length;
        // The draft's voice note, with its waiting recordings (and words still coming, which land at the Bind).
        // Bound to the box it was bound to at the close, so words that began in the description land there.
        if (draft?.Voice is { } note)
        {
            voice = note;
            voiceBox = null;
            BindVoice(draft.VoiceInDescription ? DescriptionBox : TitleBox);
            WatchVoice();
        }
        RefreshPictures();
        PaintOptions();
        PaintAddButtons();
    }

    /// <summary>
    /// "+ Add" again while the window is open (TasksBoard.OpenAddTask): a workspace that was only the default follows
    /// <paramref name="defaultTarget"/>, the one in front now; one picked by hand stays.
    /// </summary>
    internal void FollowDefault(TaskPlaceChoice defaultTarget)
    {
        if (targetPicked) return;
        target = defaultTarget;
        JudgeClaude();
        PaintOptions();
        PaintAddButtons();
    }

    // A workspace choice as the workspaces are now (Places): renamed, with its new name and colour; null when it is gone.
    // "None" is always there.
    TaskPlaceChoice? AsNow(TaskPlaceChoice choice) =>
        choice.Workspace.HasNoValue
            ? choice
            : Places().Where(p => !p.IsGroup && p.Workspace.Equals(choice.Workspace))
                .Select(p => new TaskPlaceChoice(p.Workspace, p.Name, p.Colour))
                .FirstOrDefault();

    /// <summary>
    /// The first show: at the size it had last in this run (none: the XAML's), centred on the screen as a new task window
    /// is. `size` is the last one's, kept by TasksBoard.
    /// </summary>
    internal void Open(Size? size)
    {
        if (size is { } last)
        {
            Width = last.Width;
            Height = last.Height;
        }
        if (Quiet)
        {
            // The tests: off every screen and never active, as the panel's tests keep theirs.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            ShowActivated = false;
        }
        Show();
    }

    // The title bar in the dark, to match the window (DWMWA_USE_IMMERSIVE_DARK_MODE), as the task window does.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var dark = Theme.IsPaper ? 0 : 1; // light under Paper
        _ = NativeMethods.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    const uint DwmUseImmersiveDarkMode = 20;

    /// <summary>Activates the window where it is (no seam: the tests, or a copy with no activator).</summary>
    internal void ActivateHere()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!Quiet) Activate();
    }

    // Any close, Esc and the × included: the draft goes back to TasksBoard unless the close was Discard's or an add's. A
    // microphone still listening stops first, so it is never left on unseen: its words are made and wait in the draft's
    // note. One still opening is closed (VoiceNote.Away), so it can never open after the window is gone; words being made
    // carry on into the draft. Discard and an add reset the note: a recording thrown away, the waiting ones' temp files
    // gone (an add has copied them under the task already).
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        voiceWatch?.Dispose();
        voice.Away();
        if (cleared) voice.Reset();
        Leaving?.Invoke(cleared || !Written ? null : new AddTaskDraft(TitleBox.Text, DescriptionBox.Text, [.. pictures], quadrant,
            target, voice, targetPicked, ReferenceEquals(voiceBox, DescriptionBox), onThisPc));
    }

    // Whether anything was written: a title, a description, a picture or a recording, a note still under way, or its words still to be placed. Flags
    // and a workspace alone are not a draft.
    bool Written => TitleBox.Text.Trim().Length > 0 || DescriptionBox.Text.Trim().Length > 0 || pictures.Count > 0
                    || voice.Pending.Count > 0 || voice.Busy || voice.WordsWaiting;

    // --- keys --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A key in the window, as one method the tests drive without a real key event; whether it was used. Shift+Enter, from
    /// anywhere in the window, adds the task and starts Claude where the panel can start it (a note where it cannot).
    /// Plain Enter in the description is a new line, left to the box; in the title it moves on to the description.
    /// `repeat` is a held key's repeat (KeyEventArgs.IsRepeat).
    /// </summary>
    internal bool Press(Key key, ModifierKeys modifiers, bool repeat = false)
    {
        // The voice note's keys come first (see the header): Ctrl+M, and while it listens or writes, Enter (Shift+Enter
        // too) and Esc. A start binds the note to the box that had the keyboard last.
        if (key == Key.M && modifiers == ModifierKeys.Control) Follow(lastBox);
        // An Esc that takes the note's message away ("No words were heard.") is used up: VoiceNote.Key clears the line and
        // leaves the key to the box, where it would close the window too. The next Esc closes it.
        var saying = voice.Says;
        if (voice.Key(key, modifiers)) return true;
        if (key == Key.Escape && saying) return true;
        // Any fresh key ends the hold that began with the title's Enter.
        if (!repeat) titleEnterHeld = false;
        var enter = key is Key.Enter or Key.Return;
        // A held Enter in the title moves to the description once; its repeats type nothing there, so holding it a moment
        // too long leaves no blank lines. A fresh Enter in the description, and its repeats, are line breaks.
        if (enter && repeat && modifiers == ModifierKeys.None && titleEnterHeld) return true;
        var focused = FocusManager.GetFocusedElement(this);
        switch (key)
        {
            // Esc closes and keeps the draft (OnClosed).
            case Key.Escape when modifiers == ModifierKeys.None:
                Close();
                return true;
            // Shift+Enter adds, wherever the keyboard is. The key is used up also when the add is refused, so no line break
            // is typed, and a held key's repeats do nothing.
            case Key.Enter or Key.Return when modifiers == ModifierKeys.Shift:
                if (!repeat) AddByKey(startClaude: CanStartClaude);
                return true;
            // Enter in the title moves on to the description: a title is one line.
            case Key.Enter or Key.Return when modifiers == ModifierKeys.None && ReferenceEquals(focused, TitleBox):
                ShowMarkdown(true);
                DescriptionBox.Focus();
                DescriptionBox.CaretIndex = DescriptionBox.Text.Length;
                titleEnterHeld = true;
                return true;
            default:
                return false;
        }
    }

    // Set by the Enter that moves the keyboard from the title to the description, until the next fresh key.
    bool titleEnterHeld;

    // An add by key. With no title and no picture nothing is added: the problem line says so and the keyboard goes to the
    // title (the next edit takes the line away, Edited). The description's text stays as it was.
    void AddByKey(bool startClaude)
    {
        if (!CanAdd)
        {
            ShowProblem(WriteTitleFirstText);
            TitleBox.Focus();
            return;
        }
        Add(startClaude);
    }

    // --- adding ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether Claude can start on a new task on the chosen workspace: the panel handed in the action, and the App's rule
    /// (ClaudeStartsOn: sessions on, Claude Code installed, a folder to start in) says yes there, as it does for the bar's
    /// box. "Add and start Claude" is then the main button and Shift+Enter's; otherwise it is not shown and Shift+Enter adds
    /// a note, so an add never ends in a message box, an install offer or a folder pick list nobody asked for.
    /// </summary>
    bool CanStartClaude => claudeStarts;

    // Whether "On this PC" is offered: a server is paired (TasksWindowActions.StartHereOffered). None (the tests): never.
    bool OffersThisPc => Actions?.StartHereOffered?.Invoke() ?? false;

    /// <summary>For the tests: whether "On this PC" is ticked.</summary>
    internal bool OnThisPc { get => onThisPc; set { onThisPc = value; PaintAddButtons(); } }

    // Judged again whenever the workspace changes (Start, a pick, FollowDefault). No rule given (the tests): yes wherever
    // the action is.
    void JudgeClaude() =>
        claudeStarts = Actions?.AddNoteAndStartClaude is not null && target is not null
                       && (Actions.ClaudeStartsOn?.Invoke(target.Workspace) ?? true);

    // Judged again on the same workspace (the window activated, an add about to start Claude): the buttons and the hint
    // follow when the answer changed.
    void RejudgeClaude()
    {
        var was = claudeStarts;
        JudgeClaude();
        if (was != claudeStarts) PaintAddButtons();
    }

    /// <summary>
    /// "Add as a note" or "Add and start Claude" (Shift+Enter is the second where Claude can start): the task with this
    /// title, this description and its pictures, these flags, on this workspace; the window closes and the draft goes.
    /// Whether it was added. A refusal leaves everything as it was and says why on the window's own problem line (the
    /// panel may be closed), until the next edit.
    /// </summary>
    internal bool Add(bool startClaude)
    {
        if (!CanAdd || target is null || Actions is null) return false;
        // Nothing while a voice note is under way: its words would come after the add, into a window gone. The problem
        // line says so, so a press of an add button is not a press of nothing; it goes when the note is over (WatchVoice).
        if (voice.Busy)
        {
            ShowProblem(VoiceBusyText);
            return false;
        }
        // Claude may have become unable to start here since the buttons were drawn: then the add is a note.
        if (startClaude)
        {
            RejudgeClaude();
            startClaude = claudeStarts;
        }
        // "Add and start Claude" carries the "On this PC" box, counted only while it is on show (OffersThisPc), so a tick
        // left in a draft from when a server was paired pins nothing after the server is gone.
        var pinHere = startClaude && onThisPc && OffersThisPc;
        Func<string, Maybe<Guid>, Quadrant, Func<Guid, Result<string>>?, Result>? add = startClaude
            ? Actions.AddNoteAndStartClaude is { } start ? (t, w, q, d) => start(t, w, q, d, pinHere) : null
            : Actions.AddNote;
        if (add is null) return false;
        // A workspace removed while the window was open: refused here rather than given a task that Prune would then free.
        if (AsNow(target) is not { } place)
        {
            ShowProblem($"The workspace {target.Name} is gone. Pick another one.");
            return false;
        }
        // With no words in the title, a task of pictures is called "Picture" or "Pictures" (TaskImages.TitleFor).
        var title = TaskImages.TitleFor(TitleBox.Text.Trim(), pictures.Count);
        var added = add(title, place.Workspace, quadrant, Describe());
        if (added.IsFailure)
        {
            ShowProblem($"The task was not added: {added.Error}");
            return false;
        }
        cleared = true;
        Close();
        return true;
    }

    // What the add hands TaskService.AddNote, as the panel's add box did before this window: none for a task with no
    // description and no pictures; the text alone; or the writer that saves the pictures under the new task's id, which
    // only exists once the board makes the task, and joins their lines after the text. A copy of the list, so nothing
    // pasted during the add changes what is written. The voice note's waiting recordings are saved the same way, their
    // lines after the pictures' (VoiceNotes.Attach), as the bar's add box does it.
    Func<Guid, Result<string>>? Describe()
    {
        var text = DescriptionBox.Text.TrimEnd().TrimStart('\r', '\n');
        TaskImageFiles.Pending[] waiting = [.. pictures];
        PendingRecording[] recordings = [.. voice.Pending];
        if (waiting.Length == 0 && recordings.Length == 0 && text.Length == 0) return null;
        if (waiting.Length == 0 && recordings.Length == 0) return _ => Result.Success(text);
        return id => TaskImageFiles.Save(StateDir, id, waiting, Now())
            .Map(saved => TaskImages.Join(text, saved))
            .Bind(described => VoiceNotes.Attach(StateDir, id, described, recordings, Now()));
    }

    /// <summary>Discard: the window closes and keeps nothing.</summary>
    internal void Discard()
    {
        cleared = true;
        Close();
    }

    void ShowProblem(string? text)
    {
        ProblemText.Text = text ?? "";
        ProblemText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // Any edit (the title, the description, the pictures, a flag, the workspace) takes the problem line away: it said
    // why the last try did not add, and the next try is a new one.
    void Edited() => ShowProblem(null);

    // The add buttons, at the window's right edge: "Add as a note", then "Add and start Claude", the main (blue) button and the
    // rightmost, only where Claude can start on the chosen workspace; where it cannot, "Add as a note" is the main one. Both
    // are off while there is nothing to add: no title and no picture. The hint line under the flags names the key:
    // Shift+Enter adds (and starts Claude where it can).
    void PaintAddButtons()
    {
        AddEnd.Children.Clear();
        var canStart = CanStartClaude;
        // "On this PC", left of the add buttons, as it changes what "Add and start Claude" does (see onThisPc).
        if (canStart && OffersThisPc)
        {
            var box = new CheckBox
            {
                Content = OnThisPcText,
                IsChecked = onThisPc,
                Foreground = Ink,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0),
                Focusable = false,
                ToolTip = "Start Claude on this PC instead of a paired server; the task is pinned here, so later starts stay here too",
            };
            AutomationProperties.SetName(box, OnThisPcText);
            box.Click += (_, _) => onThisPc = box.IsChecked == true;
            AddEnd.Children.Add(box);
        }
        var note = Make(AddAsNoteText, AddAsNoteText, () => Add(startClaude: false), canStart ? Look.Secondary : Look.Main,
            tip: canStart ? "Add the task for you, without starting Claude" : "Add the task for you, without starting Claude (Shift+Enter)");
        note.IsEnabled = CanAdd;
        AddEnd.Children.Add(note);
        if (canStart)
        {
            note.Margin = new Thickness(0, 0, 8, 0);
            var start = Make(AddAndStartClaudeText, AddAndStartClaudeText, () => Add(startClaude: true), Look.Main,
                tip: "Add the task and start a Claude session on it in the background (Shift+Enter)");
            start.IsEnabled = CanAdd;
            AddEnd.Children.Add(start);
        }
        HintText.Text = canStart
            ? "Shift+Enter adds it and starts Claude. Esc closes and keeps what you wrote."
            : "Shift+Enter adds it as a note. Esc closes and keeps what you wrote.";
    }

    // --- the flags and the workspace ---------------------------------------------------------------------------------

    // The two flags at the left; the workspace, a grey word and its chip, at the right edge. A long name is trimmed, not the arrow.
    void PaintOptions()
    {
        FlagPills.Children.Clear();
        PlacePart.Children.Clear();
        FlagPills.Children.Add(FlagToggle(TaskFlag.Important, "Important", ImportantText));
        FlagPills.Children.Add(FlagToggle(TaskFlag.Urgent, "Urgent", UrgentText));
        var word = new TextBlock { Text = "Workspace", Foreground = HeaderInk, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        DockPanel.SetDock(word, Dock.Left);
        PlacePart.Children.Add(word);
        var name = new TextBlock { Text = target?.Name ?? "none", FontSize = 12, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var arrow = new TextBlock { Text = "▾", FontSize = 12, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(arrow, Dock.Right);
        Button? chip = null;
        chip = Make(new DockPanel { Children = { arrow, name } }, WorkspaceChipText, () => OpenPlaceMenu(chip!), Look.Pill, tip: "Where the task goes");
        chip.MaxWidth = 220;
        PlacePart.Children.Add(chip);
    }

    // A flag: "Important" or "Urgent". On, it reads "✓ Important" on a filled button with a light edge; off, the plain
    // word on the plain fill. The automation status says "on" or "off".
    Button FlagToggle(TaskFlag flag, string word, string name)
    {
        var on = flag == TaskFlag.Important ? quadrant.IsImportant() : quadrant.IsUrgent();
        var toggle = Make(on ? $"✓ {word}" : word, name, () => ToggleFlag(flag), Look.Pill, tip: on ? $"{word}: on. Click to turn it off" : $"{word}: off. Click to turn it on");
        if (on)
        {
            toggle.Background = FlagOnFill;
            toggle.BorderBrush = FlagOnEdge;
        }
        toggle.Margin = new Thickness(0, 0, 8, 0);
        AutomationProperties.SetItemStatus(toggle, on ? "on" : "off");
        return toggle;
    }

    void ToggleFlag(TaskFlag flag)
    {
        quadrant = quadrant.With(flag, !(flag == TaskFlag.Important ? quadrant.IsImportant() : quadrant.IsUrgent()));
        Edited();
        PaintOptions();
    }

    /// <summary>For the tests: the workspace menu the chip opened last, if it is open.</summary>
    internal ContextMenu? PlaceMenu { get; private set; }

    // The chip's menu, the panel's one workspace menu (WorkspaceChipMenu), from the workspaces as they are now. A pick is
    // where the task goes, picked by hand, so it stays (targetPicked).
    void OpenPlaceMenu(Button chip)
    {
        var places = Places();
        var menu = WorkspaceChipMenu.Build(places, target?.Workspace ?? Maybe<Guid>.None, workspace =>
        {
            if (places.Where(p => !p.IsGroup && p.Workspace.Equals(workspace))
                    .Select(p => new TaskPlaceChoice(p.Workspace, p.Name, p.Colour))
                    .FirstOrDefault() is { } picked)
            {
                target = picked;
                targetPicked = true;
            }
            PlaceMenu = null;
            Edited();
            JudgeClaude();
            PaintOptions();
            PaintAddButtons();
        }, chip);
        menu.Closed += (_, _) => { if (PlaceMenu == menu) PlaceMenu = null; };
        PlaceMenu = menu;
        menu.IsOpen = true;
    }

    // --- the description: markdown or preview ------------------------------------------------------------------------

    void ShowMarkdown(bool markdown)
    {
        EditTabs.Children.Clear();
        EditTabs.Children.Add(Segment(WriteText, markdown, () => ShowMarkdown(true)));
        EditTabs.Children.Add(Segment(PreviewText, !markdown, () => ShowMarkdown(false)));
        DescriptionField.Visibility = markdown ? Visibility.Visible : Visibility.Collapsed;
        PreviewField.Visibility = markdown ? Visibility.Collapsed : Visibility.Visible;
        if (!markdown) DrawPreview();
    }

    // The description drawn as markdown: when Preview is pressed, and again on every change of the description while the
    // Preview is on show (a voice note's words, a paste into the title).
    void DrawPreview()
    {
        var document = MarkdownBlocks.Render(DescriptionBox.Text, MarkdownBlocks.Open, taskOf: Actions?.TaskOf);
        document.FontSize = 13.5;
        document.Foreground = Ink;
        PreviewBox.Document = document;
    }

    /// <summary>For the tests: the Write or the Preview segment of the switch pressed.</summary>
    internal void ShowPreview(bool preview) => ShowMarkdown(!preview);

    // One side of the Write | Preview switch. The one on show is told by more than its fill: its word is bold and the fill
    // is a lighter grey, the other has no fill and grey text.
    Button Segment(string text, bool on, Action press) =>
        Make(text, text, press, on ? Look.SegmentOn : Look.Segment);

    // --- pictures ----------------------------------------------------------------------------------------------------

    /// <summary>A paste or drop on either box: true when it held pictures, which wait under the description.</summary>
    internal bool PastePictures(IDataObject data) => PicturePaste.Took(TaskImageFiles.FromData(data), taken =>
    {
        pictures.AddRange(taken);
        RefreshPictures();
    });

    /// <summary>
    /// A paste into the title. The title is one line, and with AcceptsReturn off WPF would cut a paste at its first line
    /// break, losing the rest. So a paste of several lines is taken apart as the add boxes take a note (TaskNote.Split):
    /// its first line goes into the title at the caret, and the lines after it go to the end of the description, on a
    /// line of their own when it already has text. A paste of one line is left to the box.
    /// </summary>
    internal void PasteIntoTitle(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText)
            || e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string text
            || text.IndexOfAny(['\r', '\n']) < 0) return;
        e.CancelCommand();
        var (title, body) = TaskNote.Split(text, 0);
        var at = TitleBox.SelectionStart;
        TitleBox.SelectedText = title;
        TitleBox.Select(at + title.Length, 0);
        if (body.Length == 0) return;
        var lines = body.Replace("\n", Environment.NewLine);
        var before = DescriptionBox.Text.TrimEnd('\r', '\n');
        DescriptionBox.Text = before.Trim().Length == 0 ? lines : before + Environment.NewLine + lines;
    }

    // "Add picture…": the files picked, read as a drop of those files is (TaskImageFiles.FromFile through FromData).
    void PickPictures()
    {
        var files = PickPictureFiles();
        if (files.Count == 0) return;
        PastePictures(new DataObject(DataFormats.FileDrop, files.ToArray()));
    }

    static IReadOnlyList<string> AskForPictureFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add a picture",
            Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files|*.*",
            Multiselect = true,
        };
        return dialog.ShowDialog() == true ? dialog.FileNames : [];
    }

    void RefreshPictures()
    {
        Pictures.Children.Clear();
        pictures.Select((picture, i) => Thumb(picture, () =>
        {
            pictures.RemoveAt(i);
            RefreshPictures();
        })).ToList().ForEach(item => Pictures.Children.Add(item));
        Pictures.Visibility = pictures.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Edited();
        PaintAddButtons();
    }

    // A waiting picture: a click on it enlarges it (OpenPendingImage, it has no file yet); its x takes it out.
    FrameworkElement Thumb(TaskImageFiles.Pending picture, Action remove)
    {
        var cross = Flat(new TextBlock { Text = "✕", Foreground = Ink, FontSize = 9 }, "Remove picture", remove, new Thickness(3, 0, 3, 1), tip: "Take this picture out");
        cross.Tag = TasksWindow.RemovePictureTag;
        cross.HorizontalAlignment = HorizontalAlignment.Right;
        cross.VerticalAlignment = VerticalAlignment.Top;
        cross.Background = Frozen(0xCC, 0x15, 0x16, 0x1A);
        var shown = TaskImageRow.Waiting(new Image { Source = picture.Thumbnail, Height = 64, Stretch = Stretch.Uniform }, () => OpenPendingImage(picture.Bytes));
        return new Border
        {
            Margin = new Thickness(0, 0, 8, 8),
            BorderBrush = ThreadEdge,
            BorderThickness = new Thickness(1),
            // The picture's square corners stay inside the curve of the edge.
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            Child = new Grid { Children = { shown, cross } },
        };
    }

    // --- the voice note ----------------------------------------------------------------------------------------------

    // The microphone's press: as Ctrl+M, the note bound to the box that had the keyboard last, then started or stopped.
    void Speak()
    {
        Follow(lastBox);
        voice.Toggle();
    }

    // A box took the keyboard: the next note's words go there. Bound now, unless a note is under way or its words wait to
    // be placed (a reopen, before its box is loaded): they keep to the box the note began in. The next start binds it
    // then (Speak, Press).
    void Follow(TextBox box)
    {
        lastBox = box;
        if (!voice.Busy && !voice.WordsWaiting) BindVoice(box);
    }

    // The problem line's "a voice note is still under way" goes as soon as the note is not, however it ended: its words
    // landed, nothing was heard, the microphone failed, or it was stopped or thrown away.
    void WatchVoice()
    {
        voiceWatch?.Dispose();
        voiceWatch = voice.Changes.Subscribe(_ =>
        {
            if (!voice.Busy && Problem == VoiceBusyText) ShowProblem(null);
        });
    }

    // The note bound to `box`, and its pieces built again: a Bind ends the pieces built before it (VoiceNote, THE STATE
    // OUTLIVES THE BOX). The card's edge is red while it listens, else the style's again (blue with the keyboard).
    void BindVoice(TextBox box)
    {
        if (ReferenceEquals(voiceBox, box)) return;
        voiceBox = box;
        voice.Bind(box, listening =>
        {
            if (listening) Card.BorderBrush = VoiceNotes.Red;
            else Card.ClearValue(Border.BorderBrushProperty);
        });
        micButton.Content = voice.MicFace(WindowVoiceLook);
        var line = voice.Line(WindowVoiceLook);
        line.Margin = new Thickness(2, 0, 0, 8);
        VoiceLine.Child = line;
        var chips = voice.Chips(WindowVoiceLook);
        chips.Margin = new Thickness(0, 0, 0, 6);
        VoiceChips.Child = chips;
    }

    // --- small parts -------------------------------------------------------------------------------------------------

    /// <summary>The kinds of button the window draws: a pill (flags, the workspace chip), the foot's secondary and main buttons (Discard is a secondary one, so its left edge shows on the window's margin), the quiet "Add picture…", and the two segments of the switch.</summary>
    enum Look { Pill, Secondary, Main, Quiet, Segment, SegmentOn }

    Button Make(string text, string name, Action press, Look look, string? tip = null) =>
        Make(new TextBlock
        {
            Text = text,
            FontSize = look is Look.Secondary or Look.Main ? 13 : 12,
            FontWeight = look is Look.Main or Look.SegmentOn ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = look is Look.Main ? Brushes.White : look is Look.Quiet or Look.Segment ? HeaderInk : Ink,
        }, name, press, look, tip);

    // The shape of each kind: its height, corners, padding, fill and edge. Every edge is 1px (clear when it has no colour),
    // so a button's size does not change with it.
    Button Make(UIElement content, string name, Action press, Look look, string? tip = null)
    {
        var (height, radius, padding) = look switch
        {
            Look.Pill => (30, 15, new Thickness(12, 0, 12, 0)),
            Look.Secondary or Look.Main => (34, 8, new Thickness(14, 0, 14, 0)),
            Look.Quiet => (28, 8, new Thickness(7, 0, 7, 0)),
            _ => (24, 6, new Thickness(10, 0, 10, 0)),
        };
        var button = Flat(content, name, press, padding, tip: tip);
        button.Height = height;
        SetRadius(button, new CornerRadius(radius));
        button.Background = look switch
        {
            Look.Main => PrimaryFill,
            Look.Quiet or Look.Segment => Brushes.Transparent,
            Look.SegmentOn => ThreadEdge,
            _ => ButtonFill,
        };
        if (look is Look.Quiet) button.Template = (ControlTemplate)FindResource("QuietButton");
        // The edge is the fill's own colour unless the kind has one of its own, so the shape ends where its edge does.
        button.BorderBrush = look is Look.Secondary ? FlagOnFill : button.Background;
        return button;
    }

    // A flat button with a name for automation and the tests. Unfocusable, so a click never takes the keyboard from the
    // box Petre is typing in.
    Button Flat(UIElement content, string name, Action press, Thickness padding, string? tip = null)
    {
        var button = new Button
        {
            Content = content,
            Template = (ControlTemplate)FindResource("FlatButton"),
            Background = ButtonFill,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = padding,
            Focusable = false,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tip,
        };
        ToolTipService.SetShowOnDisabled(button, true);
        AutomationProperties.SetName(button, name);
        button.Click += (_, e) =>
        {
            e.Handled = true;
            press();
        };
        return button;
    }

    static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Theme.Paint(Color.FromArgb(a, r, g, b)));
        brush.Freeze();
        return brush;
    }
}
