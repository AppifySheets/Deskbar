using System.Windows;
using System.Windows.Controls;
using Deskbar.App.Voice;

namespace Deskbar.App;

// VOICE NOTES IN THE BAR'S ADD BOX. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md. VoiceNote (in
// Voice\) owns the states, the keys and the pieces; this file puts them into the bar:
//
//   - the microphone at the right end of the box, a TaskButton like the camera (never focusable, so a press does not
//     take the keyboard from the box, and guarded against the second press of a double-click);
//   - the voice line under the box and the waiting recordings beside the pasted pictures. Both sit in the footer, so the
//     docked fit pass counts the lines again whenever either grows or shrinks, as the pictures row does;
//   - a press on an idle box opens it for typing first (BeginTyping, as the play and camera buttons do), so the words
//     have an open box to land in and the add hands the keyboard back to the window noted now;
//   - Ctrl+M and the listening Enter and Esc reach VoiceNote ahead of OnTaskAddKey's own (it asks first);
//   - Esc or an add empties the box and with it the note (EndTyping's clear calls Reset); a click elsewhere keeps the
//     recording going and anything waiting, as it keeps the text (Ruling 9: the box is the draft);
//   - a kept recording is saved with the new task by the add's own describe (TaskAddDescription).
public partial class FloatingBar
{
    /// <summary>The Tag of the add box's microphone, for the tests.</summary>
    internal const string TaskAddMicTag = "task-add-mic";

    VoiceNote? taskAddVoice;

    /// <summary>For the tests: the add box's voice note.</summary>
    internal VoiceNote? TaskAddVoice => taskAddVoice;

    // Built once by BuildTaskList, in the box's second column.
    Button TaskAddMicButton(TextBox box)
    {
        // Screenshots taken while speaking (VoiceNote's SCREENSHOTS WHILE SPEAKING) wait under the box like pasted pictures.
        taskAddVoice = new VoiceNote(() =>
        {
            if (!taskTyping) BeginTyping();
        }, taken =>
        {
            taskAddImages.AddRange(taken);
            PaintTaskAddPictures();
        });
        // The box's edge goes red while listening; PaintInboxAdd paints the edge for both looks and knows to.
        taskAddVoice.Bind(box, _ => PaintInboxAdd());
        // Its right-click picker is a bar menu like the others: the bar as its target, for the bar's screen scaling, and
        // the fade held while it is open (HoldFadeWhileOpen), or the bar would fade out from under it.
        var face = taskAddVoice.MicFace(TaskVoiceLook(), () =>
        {
            var menu = OwnMenus.AtPointer(this);
            HoldFadeWhileOpen(menu);
            return menu;
        });
        var button = TaskButton("Speak a note", face, () => taskAddVoice.Toggle(),
            VoiceNote.Tooltip, DoubleClickIgnored);
        button.Tag = TaskAddMicTag;
        button.Margin = new Thickness(3, 0, 0, 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(button, 1);
        return button;
    }

    // The voice line and the waiting recordings, for BuildTaskList's footer (see the header for the fit pass).
    (FrameworkElement Line, FrameworkElement Chips) TaskAddVoiceRows()
    {
        var look = TaskVoiceLook();
        var line = taskAddVoice!.Line(look);
        var chips = taskAddVoice.Chips(look);
        line.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) QueueTaskListFit();
        };
        chips.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) QueueTaskListFit();
        };
        return (line, chips);
    }

    VoiceLook TaskVoiceLook() => new(TaskInk, TaskDimInk, TaskTickEdge, Text(8.5), Text(13));
}
