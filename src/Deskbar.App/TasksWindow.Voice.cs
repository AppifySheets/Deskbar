using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.App.Voice;

namespace Deskbar.App;

// VOICE NOTES IN THE TASKS PANEL'S BOXES. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md. VoiceNote (in
// Voice\) owns the states, the keys and the pieces; this file gives each of the panel's three kinds of box one:
//
//   the add box      one note for the window's life (the box is the XAML's). The microphone in AddBoxGrid's second
//                    column, the line under the box, the recordings under the pictures. HideAdd resets it; the add's
//                    describe saves its recordings (AddDescription).
//   the subtask box  one note, since one subtask box is open at a time, bound to each box a redraw builds. Closing the
//                    box (Esc, its thread gone) resets it; a refused add keeps its recordings waiting, as its pictures.
//   a comment box    one note PER TASK, kept like the text drafts (`drafts`): a redraw mid-recording builds a new box and
//                    the note carries on into it. The manager's box is the same builder, under ManagerSession.PageId.
//                    Post saves the recordings with the comment; a refusal forgets the copies and keeps them waiting.
//
// KEYS FIRST, AT THE WINDOW. The panel reads Esc (and its navigation keys) in the WINDOW's PreviewKeyDown, which tunnels
// ahead of any box's own handler, so a box's handler would hear Esc only after the window had already closed the box.
// So the window asks VoiceKey first: when the key's source is a box with a note, the note gets Ctrl+M and, while
// listening, Enter and Esc, before Escape, Navigate or the box's own Enter. The boxes are found through a weak table, so a
// box dropped by a redraw is not kept alive by it.
public partial class TasksWindow
{
    /// <summary>The Tag of a box's microphone in the panel, for the tests.</summary>
    internal const string MicTag = "voice-mic";

    // The microphone's outline on the panel's dark boxes: lighter than ThreadEdge, which would vanish on them.
    static readonly Brush MicEdge = Frozen(0xFF, 0x5A, 0x5D, 0x66);

    // The add box's edge as the XAML draws it, to put back after listening.
    static readonly Brush AddEdge = Frozen(0xFF, 0x4F, 0x8C, 0xFF);

    readonly ConditionalWeakTable<TextBox, VoiceNote> voiceBoxes = new();
    readonly Dictionary<Guid, VoiceNote> commentVoices = [];
    VoiceNote? addVoice;
    VoiceNote? subtaskVoice;

    /// <summary>For the tests: the add box's voice note.</summary>
    internal VoiceNote? AddVoice => addVoice;

    /// <summary>For the tests: a task's comment box's voice note, if one was made.</summary>
    internal VoiceNote? CommentVoice(Guid id) => commentVoices.GetValueOrDefault(id);

    static VoiceLook PanelVoiceLook => new(Ink, DimInk, MicEdge, 11, 20);

    // The window's PreviewKeyDown asks this first (see KEYS FIRST, AT THE WINDOW): whether a box's note took the key.
    bool VoiceKey(KeyEventArgs e) =>
        e.OriginalSource is TextBox box && voiceBoxes.TryGetValue(box, out var voice) && voice.Key(e.Key, Keyboard.Modifiers);

    // A note bound to a box: registered for VoiceKey, with the box's own way of showing the red edge.
    void BindVoice(VoiceNote voice, TextBox box, Action<bool> mark)
    {
        voice.Bind(box, mark);
        voiceBoxes.AddOrUpdate(box, voice);
    }

    // The microphone as one of the panel's flat buttons, never focusable: a press must not take the keyboard from the box.
    Button MicButton(VoiceNote voice)
    {
        var button = Flat(voice.MicFace(PanelVoiceLook), "Speak a note", voice.Toggle, new Thickness(0));
        button.Tag = MicTag;
        button.Focusable = false;
        button.Background = Brushes.Transparent;
        button.ToolTip = VoiceNote.Tooltip;
        button.VerticalAlignment = VerticalAlignment.Bottom;
        button.Margin = new Thickness(6, 0, 0, 0);
        return button;
    }

    // --- the add box ----------------------------------------------------------------------------------------------------

    // Once, from the constructor, after the add box's other wiring.
    void WireAddVoice()
    {
        // Screenshots taken while speaking (VoiceNote's SCREENSHOTS WHILE SPEAKING) wait with the box's pasted pictures; so
        // in the two boxes below.
        addVoice = new VoiceNote(takePictures: taken =>
        {
            addImages.AddRange(taken);
            RefreshAddPictures();
        });
        BindVoice(addVoice, AddBox, listening => AddBoxEdge.BorderBrush = listening ? VoiceNotes.Red : AddEdge);
        var mic = MicButton(addVoice);
        Grid.SetColumn(mic, 1);
        AddBoxGrid.Children.Add(mic);
        // The line right under the box's own line, the waiting recordings after the pictures.
        AddStack.Children.Insert(AddStack.Children.IndexOf(AddLine) + 1, addVoice.Line(PanelVoiceLook));
        AddStack.Children.Add(addVoice.Chips(PanelVoiceLook));
    }

    // --- the subtask box ------------------------------------------------------------------------------------------------

    // The subtask box's microphone, for a box SubtaskBox just built; `edge` is the box's border.
    Button SubtaskMic(TextBox box, Border edge)
    {
        subtaskVoice ??= new VoiceNote(takePictures: taken =>
        {
            subtaskImages.AddRange(taken);
            RefreshSubtaskPictures();
        });
        BindVoice(subtaskVoice, box, listening => edge.BorderBrush = listening ? VoiceNotes.Red : ThreadEdge);
        return MicButton(subtaskVoice);
    }

    // --- a comment box --------------------------------------------------------------------------------------------------

    // The note of a task's comment box, made on first use and kept across redraws (see the header).
    VoiceNote CommentVoiceFor(Guid id)
    {
        if (!commentVoices.TryGetValue(id, out var voice))
            commentVoices[id] = voice = new VoiceNote(takePictures: taken =>
            {
                if (!pendingImages.TryGetValue(id, out var list)) pendingImages[id] = list = [];
                list.AddRange(taken);
                RefreshPending(id);
            });
        return voice;
    }

    // The per-task notes that hold nothing any more (VoiceNote.Spent: at rest, nothing waiting, no box on screen) go, so
    // the table does not keep one for every task whose comment box was ever drawn, closed and deleted ones included.
    // Called at each redraw; a task drawn again simply gets a fresh note.
    void PruneCommentVoices() =>
        commentVoices.Where(pair => pair.Value.Spent).Select(pair => pair.Key).ToList().ForEach(id => commentVoices.Remove(id));

    // The comment box's microphone, for a box CommentBox just built; `edge` is the box's rounded border.
    Button CommentMic(Guid id, TextBox box, Border edge)
    {
        var voice = CommentVoiceFor(id);
        BindVoice(voice, box, listening => edge.BorderBrush = listening ? VoiceNotes.Red : ThreadEdge);
        return MicButton(voice);
    }
}
