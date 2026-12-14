using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE ADD BOX AND ITS ROW IN THE INBOX LOOK (Deskbar task 740a2231; the owner: the box and the row under it did not fit
// the new design). Only the drawing changes, and only while the tasks panel shows its Inbox: typing, pictures, Enter
// (which starts Claude since task 64c9eb8f), Ctrl+Enter, Esc, the placeholder's words, the chip's menu, the toggles' meaning and the play button's work are all
// FloatingBar.TaskList.cs's, and the old look is put back exactly when the Inbox goes.
//
// What the row under the box holds, today and in this look (the panel button and Manager went to the list's foot,
// FloatingBar.InboxFooter.cs):
//   the workspace chip      where a note typed now goes; its press opens the workspace menu (OpenAddTargetMenu).
//                           Here: an outline, a dot in the workspace's colour, the full name, a small down arrow, as the
//                           chip on an Inbox line. "none" has no dot and its word in the second ink;
//   the parent chip         "↳ <parent> ×", only while "Add subtask…" adds under a task; its press drops the parent.
//                           Kept, restyled the same quiet way;
//   the two modes           note and open-in-window (Deskbar task 9f8b98d0: they pick what Enter does, at most one on;
//                           the play glyph went in task 34d27173).
//                           Off: the glyph in the second ink on nothing; on: a light filled pill with the glyph dark on
//                           it, so on and off differ by fill, not by colour alone. Their tooltips say what Enter does;
//   On this PC              a PC glyph toggle after the modes (OnThisPcToggle), drawn as a mode toggle: filled while on.
// The important and urgent toggles and the camera left the row with task 9f8b98d0.
// The row stays always shown, as it is today (Ruling 12: a row that came and went with the keyboard made the list jump).
//
// HOW IT STAYS THE BAR'S OWN. The controls are the ones BuildTaskList made, and the bar's own paints keep setting what
// they set (the chip's name, the toggles' "on" or "off"). In this look each control's face is swapped for one drawn here,
// and the face follows what the bar set: the chip's name and target (PaintTaskChips' hook), the toggles' automation
// status (a value-changed listener on it, which PaintAddFlags sets on every paint). Leaving the Inbox puts every original
// face, template and brush back.
public partial class FloatingBar
{
    bool inboxAddShown;
    bool inboxAddWired;
    object? oldChipContent;
    object? oldParentContent;
    // The three mode toggles' own faces while the Inbox look is off, and their pill faces while it is on.
    readonly Dictionary<Button, object> oldModeContent = [];
    readonly Dictionary<Button, (Border Pill, TextBlock Glyph)> inboxModeFaces = [];
    Border? inboxChipFace;
    System.Windows.Shapes.Ellipse? inboxChipDot;
    TextBlock? inboxChipName;
    TextBlock? inboxChipArrow;
    Border? inboxParentFace;
    TextBlock? inboxParentLabel;

    internal const string InboxAddChipTag = "inbox-add-chip";
    internal const string InboxAddToggleTag = "inbox-add-toggle";

    // The add box's rounded face (the mockup's .b-add): a full radius, the field's own fill and edge from the box's
    // properties, so the keyboard's blue edge is a property change. Sealed for the tests' threads.
    static readonly ControlTemplate InboxAddBoxTemplate = Sealed((ControlTemplate)XamlReader.Parse(
        """
        <ControlTemplate TargetType="TextBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="11"
                  Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
            <ScrollViewer x:Name="PART_ContentHost" Focusable="False" VerticalAlignment="Center"
                          HorizontalScrollBarVisibility="Hidden" VerticalScrollBarVisibility="Hidden" />
          </Border>
        </ControlTemplate>
        """));

    internal static readonly Brush InboxFieldFill = Frozen(0xFF, 0x0F, 0x12, 0x18);
    internal static readonly Brush InboxFieldEdge = Frozen(0xFF, 0x2E, 0x36, 0x44);
    internal static readonly Brush InboxFieldFocusEdge = Frozen(0xFF, 0x8A, 0xB4, 0xFF);
    internal static readonly Brush InboxToggleOnFill = Frozen(0xFF, 0xEE, 0xF1, 0xF6);
    internal static readonly Brush InboxToggleOnInk = Frozen(0xFF, 0x1B, 0x1C, 0x21);

    // The look on show, both ways. Cheap when nothing changed; called from the list's paints (PaintInboxFooterLook) and
    // from PaintTaskChips.
    void PaintInboxAdd()
    {
        if (taskAddBox is null || taskAddPlaceholder is null || taskAddChip is null || taskAddParentChip is null) return;
        WireInboxAdd();
        var on = InboxBarOn;
        if (on != inboxAddShown)
        {
            inboxAddShown = on;
            if (on)
            {
                oldChipContent = taskAddChip.Button.Content;
                oldParentContent = taskAddParentChip.Content;
                taskAddChip.Button.Content = InboxChipFace();
                taskAddParentChip.Content = InboxParentFace();
                // Each mode toggle's glyph in a pill, filled while that mode is on (Deskbar task 9f8b98d0).
                ModeButtons().ForEach(x =>
                {
                    oldModeContent[x.Button] = x.Button.Content;
                    x.Button.Content = InboxModeFace(x.Button, x.Glyph);
                });
                taskAddBox.Template = InboxAddBoxTemplate;
                taskAddBox.Padding = new Thickness(9, 3, 9, 3);
                taskAddPlaceholder.Margin = new Thickness(12, 0, 10, 0);
            }
            else
            {
                taskAddChip.Button.Content = oldChipContent;
                taskAddParentChip.Content = oldParentContent;
                ModeButtons().Where(x => oldModeContent.ContainsKey(x.Button)).ToList().ForEach(x => x.Button.Content = oldModeContent[x.Button]);
                inboxModeFaces.Clear();
                // The tooltip the bar gave it (TaskChip).
                taskAddChip.Button.ToolTip = "Choose the workspace for the note";
                taskAddBox.Template = TaskAddBoxTemplate;
                taskAddBox.Padding = new Thickness(4, 2, 4, 2);
                taskAddPlaceholder.Margin = new Thickness(7, 0, 6, 0);
            }
        }
        // The brushes and texts, every time: the bar's own paints set the old look's, and a text size may have changed.
        taskAddBox.Background = on ? InboxFieldFill : TaskFieldFill;
        // Red while the microphone listens (FloatingBar.TaskVoice.cs), whichever look is on.
        taskAddBox.BorderBrush = taskAddVoice?.Listening == true ? Voice.VoiceNotes.Red
            : !on ? TaskPickedEdge : taskAddBox.IsKeyboardFocusWithin ? InboxFieldFocusEdge : InboxFieldEdge;
        taskAddPlaceholder.Foreground = on ? InboxLook.Ink2 : TaskDimInk;
        if (!on) return;
        PaintInboxChip();
        ModeButtons().ForEach(x => PaintInboxMode(x.Button));
        if (inboxParentLabel is not null && taskAddParentLabel is not null)
        {
            inboxParentLabel.Text = $"{taskAddParentLabel.Text}  ×";
            inboxParentLabel.FontSize = Text(8.5);
            inboxParentLabel.MaxWidth = 2 * ChipTextCeiling + 20;
        }
    }

    // The toggles drawn as pills here, each with its glyph: the two modes, then "On this PC".
    List<(Button Button, string Glyph)> ModeButtons() =>
        new[]
            {
                (taskAddNote, ModeLook(TaskAddMode.Note).Glyph), (taskAddStartOpen, ModeLook(TaskAddMode.StartAndOpen).Glyph),
                (taskAddOnThisPc, OnThisPcGlyph),
            }
            .Where(x => x.Item1 is not null).Select(x => (x.Item1!, x.Item2)).ToList();

    // Once: the box's edge follows the keyboard, and each mode toggle's face follows the "on" or "off" PaintAddModes sets.
    void WireInboxAdd()
    {
        if (inboxAddWired || taskAddBox is null) return;
        inboxAddWired = true;
        taskAddBox.IsKeyboardFocusWithinChanged += (_, _) => PaintInboxAdd();
        var status = DependencyPropertyDescriptor.FromProperty(AutomationProperties.ItemStatusProperty, typeof(Button));
        ModeButtons().ForEach(x => status.AddValueChanged(x.Button, (_, _) => PaintInboxMode(x.Button)));
    }

    // The chip: an outline, the dot, the full name, the arrow.
    Border InboxChipFace()
    {
        inboxChipDot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        inboxChipName = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        inboxChipArrow = new TextBlock { Text = "▾", Foreground = InboxLook.Ink2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        inboxChipFace = new Border
        {
            Tag = InboxAddChipTag,
            Background = InboxLook.Surface,
            BorderBrush = InboxLook.StrongLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1, 7, 2),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { inboxChipDot, inboxChipName, inboxChipArrow } },
        };
        return inboxChipFace;
    }

    void PaintInboxChip()
    {
        if (taskAddChip is null || inboxChipName is null || inboxChipDot is null || inboxChipArrow is null) return;
        var target = taskAddTarget;
        var accent = target.HasValue ? workspaceAccents.GetValueOrDefault(target.Value) : null;
        // The full name, as the bar's own label holds it; trimmed only when the bar is narrower than it.
        inboxChipName.Text = taskAddChip.Label.Text;
        inboxChipName.Foreground = target.HasValue ? InboxLook.Ink : InboxLook.Ink2;
        inboxChipName.FontSize = Text(8.5);
        inboxChipName.MaxWidth = Math.Max(60, (taskAddChips?.ActualWidth ?? 0) * 0.6);
        inboxChipArrow.FontSize = Text(7.5);
        inboxChipDot.Fill = accent ?? InboxLook.Ink2;
        inboxChipDot.Visibility = target.HasValue ? Visibility.Visible : Visibility.Collapsed;
        taskAddChip.Button.ToolTip = taskAddSortOut ? "Claude sorts out where it goes: choose a workspace instead"
            : target.HasValue ? $"Adds to {taskAddChip.Label.Text}: choose another workspace" : "Adds to no workspace: choose one";
    }

    Border InboxParentFace()
    {
        inboxParentLabel = new TextBlock { Foreground = InboxLook.Ink2, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        inboxParentFace = new Border
        {
            Background = InboxLook.Surface,
            BorderBrush = InboxLook.StrongLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1, 7, 2),
            Child = inboxParentLabel,
        };
        return inboxParentFace;
    }

    // A mode toggle's face: its glyph in a pill that is filled while that mode is on.
    Border InboxModeFace(Button button, string text)
    {
        var glyph = new TextBlock { Text = text, FontFamily = IconFont, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var pill = new Border { Tag = InboxAddToggleTag, CornerRadius = new CornerRadius(9), Padding = new Thickness(6, 2, 6, 2), Child = glyph, Margin = new Thickness(2, 0, 0, 0) };
        inboxModeFaces[button] = (pill, glyph);
        return pill;
    }

    void PaintInboxMode(Button button)
    {
        if (!inboxAddShown || !inboxModeFaces.TryGetValue(button, out var f)) return;
        var on = AutomationProperties.GetItemStatus(button) == "on";
        f.Pill.Background = on ? InboxToggleOnFill : Brushes.Transparent;
        f.Glyph.Foreground = on ? InboxToggleOnInk : InboxLook.Ink2;
        f.Glyph.FontSize = Text(8.5);
    }

    /// <summary>For the tests: whether the add row is drawn in the Inbox look.</summary>
    internal bool AddRowInInboxLook => inboxAddShown;
}
