using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;
using Path = System.Windows.Shapes.Path;

namespace Deskbar.App.Voice;

// A RECORDING AS A PLAY CHIP. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "What the user sees": a
// recording waits under the box as a chip (play, duration, x), the way a pasted picture does, and once saved "a play chip
// under the comment in the thread plays it back".
//
// One look for both: a rounded outline holding a small play triangle and "Recording 0:14", and for a waiting recording
// its x after them. A press on the chip plays the file with the one shared MediaPlayer (VoiceNotes.PlayOrStop): another
// recording playing stops first, and a press on the one playing stops it. Never focusable, like a waiting picture's
// thumbnail, so a press does not take the keyboard from a box.
//
// THE THREAD'S ROW (Row): only TaskAudio's own paths reach it (TaskAudio.Split leaves anything else in the text), so a
// chip can only ever play one of Deskbar's own recordings, never a file a session named. A recording whose file is gone
// shows its label dimmed and plays nothing, the way a missing picture shows its path.
static class VoicePlayChip
{
    /// <summary>The Tag of a recording's chip, for the tests.</summary>
    internal const string ChipTag = "voice-play-chip";

    // A play triangle on a 8 by 8 grid.
    static readonly Geometry PlayGeometry = Frozen(Geometry.Parse("M 1.5,0.75 L 7.25,4 L 1.5,7.25 Z"));

    /// <summary>A chip that plays <paramref name="file"/>, labelled <paramref name="label"/>, with <paramref name="extra"/> (an x) after.</summary>
    public static FrameworkElement Of(string file, string label, VoiceLook look, UIElement? extra = null)
    {
        var exists = System.IO.File.Exists(file);
        var face = new StackPanel { Orientation = Orientation.Horizontal };
        face.Children.Add(new Path
        {
            Data = PlayGeometry,
            Fill = exists ? look.Ink : look.DimInk,
            Width = look.FontSize * 0.7,
            Height = look.FontSize * 0.7,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        face.Children.Add(new TextBlock { Text = label, Foreground = exists ? look.Ink : look.DimInk, FontSize = look.FontSize, VerticalAlignment = VerticalAlignment.Center });
        var play = new Button
        {
            Tag = ChipTag,
            Content = face,
            Template = VoiceNote.BareTemplate,
            Focusable = false,
            Cursor = exists ? Cursors.Hand : Cursors.Arrow,
            ToolTip = exists ? "Play the recording (press again to stop)" : "This recording's file is gone",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(play, $"Play {label}");
        play.Click += (_, e) =>
        {
            e.Handled = true;
            if (exists) VoiceNotes.PlayOrStop(file);
        };
        var inside = new StackPanel { Orientation = Orientation.Horizontal, Children = { play } };
        if (extra is not null)
        {
            if (extra is FrameworkElement element) element.Margin = new Thickness(7, 0, 0, 0);
            inside.Children.Add(extra);
        }
        return new Border
        {
            BorderBrush = look.Edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 6, 4),
            Child = inside,
        };
    }

    /// <summary>
    /// The play chips of a comment's or a description's saved recordings, or null when there are none (see the header).
    /// </summary>
    public static FrameworkElement? Row(string stateDir, IReadOnlyList<TaskRecording> recordings, VoiceLook look)
    {
        if (recordings.Count == 0) return null;
        var row = new WrapPanel { Tag = "voice-recordings", Margin = new Thickness(0, 2, 0, 6) };
        recordings
            .Select(recording => TaskAudio.Resolve(recording.Path, stateDir) is { HasValue: true } path
                ? Of(path.Value, $"Recording {TaskAudio.ClockOf(recording.Duration)}", look)
                : null)
            .OfType<FrameworkElement>()
            .ToList()
            .ForEach(chip => row.Children.Add(chip));
        return row;
    }

    static Geometry Frozen(Geometry geometry)
    {
        geometry.Freeze();
        return geometry;
    }
}
