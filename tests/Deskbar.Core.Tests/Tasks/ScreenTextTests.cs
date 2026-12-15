using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task b3d41bb0: `claude logs` read as the rows a terminal shows (ScreenText), so a dialog drawn with full-width
// rows is read as it is drawn. The frames below are built the way Claude Code 2.1.348 wrote them on IT-PC094 on
// 2026-12-15: a frame starts with ESC[H, a row shorter than the width ends with ESC[K CR LF, and a row as wide as the
// terminal (a rule, or a row padded with spaces) runs straight into the next one.
public class ScreenTextTests
{
    const int Width = 60;

    // A frame of rows: each row a full-width one (padded to Width, no line break after it) or a short one (ESC[K CR LF).
    static string Frame(params (string Text, bool Full)[] rows) =>
        "\u001b[H" + string.Concat(rows.Select(row => row.Full ? row.Text + new string(' ', Width - ResumeLanding.StripEscapes(row.Text).Length) : row.Text + "\u001b[K\r\n"))
        + "\u001b[20;3H\u001b[m";

    static readonly string Rule = new('─', Width);

    // A permission dialog whose question and options Claude Code padded to the width: read line by line, its question,
    // "❯ 1. Yes" and "2. No" were one line, the shape of the live dialog measured on IT-PC094.
    static readonly string Permission = Frame(
        ("● Running 1 shell command…", false),
        (Rule, true),
        (" Bash command", false),
        (" Do you want to proceed?", true),
        (" \u001b[38;2;177;185;249m❯ \u001b[38;2;153;153;153m1. Yes", true),
        ("   2. No", false),
        ("", true),
        (" tab to amend · esc to cancel", false),
        (Rule, true));

    [Fact]
    public void A_row_as_wide_as_the_terminal_ends_where_the_terminal_wraps_it()
    {
        var rows = ScreenText.Rows(Permission);
        Assert.Equal(new[] { "● Running 1 shell command…", Rule, " Bash command", " Do you want to proceed?", " ❯ 1. Yes", "   2. No", "", " tab to amend · esc to cancel", Rule }, rows);
    }

    [Fact]
    public void A_dialog_drawn_with_full_width_rows_is_read_with_all_its_options()
    {
        var dialog = ScreenDialog.Of(Permission).Value;
        Assert.Equal(new[] { "1. Yes", "2. No" }, dialog.Options);
        Assert.Equal(("Do you want to proceed?", 0), (dialog.Text[^1], dialog.Selected));
    }

    // The account picker with its rule as wide as the terminal: the headline is the row under it, as the screen shows it.
    [Fact]
    public void The_account_picker_under_a_full_width_rule_is_read_with_its_headline_and_four_options()
    {
        var picker = Frame(
            (new string('▔', Width), true),
            ("  This session belongs to another account", false),
            ("", false),
            ("  Started as    a@example.com", false),
            ("", false),
            ("  ❯ Exit Claude Code", false),
            ("    Change login", false),
            ("    Copy to b@example.com (Org) and continue", true),
            ("    Continue, and don't ask again", false),
            ("", false),
            ("  enter to confirm · esc to exit", false));
        var dialog = ScreenDialog.Of(picker).Value;
        Assert.Equal(new[] { "Exit Claude Code", "Change login", "Copy to b@example.com (Org) and continue", "Continue, and don't ask again" }, dialog.Options);
        Assert.Equal(("This session belongs to another account", true), (dialog.Text[0], dialog.OtherAccount));
    }

    // Right-aligned text is placed by erasing and moving the cursor forward (ESC[nX ESC[nC), not by writing spaces.
    [Fact]
    public void Text_moved_to_with_cursor_forward_keeps_its_column()
    {
        var rows = ScreenText.Rows("\u001b[H" + Rule + "\r\n\u001b[40X\u001b[40Ceffort\u001b[K\r\n");
        Assert.Equal(new[] { Rule, new string(' ', 40) + "effort" }, rows);
    }

    // `claude logs` prints recent frames one after another; a hidden attach resizes the session, so the frames before the
    // last may be wider, and their rows (another dialog, or none) must not be read.
    [Fact]
    public void Only_the_last_frame_is_read()
    {
        var wider = "\u001b[H" + new string('─', 90) + "\r\n  ❯ Old answer\r\n    Other\r\n  esc to cancel\r\n" + string.Concat(Enumerable.Repeat("filler\r\n", 30));
        var rows = ScreenText.Rows(wider + Permission);
        Assert.Equal((" ❯ 1. Yes", 9), (rows[4], rows.Count));
        Assert.Equal(new[] { "1. Yes", "2. No" }, ScreenDialog.Of(wider + Permission).Value.Options);
    }

    // A wide character takes two columns, so a row of them wraps at half as many characters.
    [Fact]
    public void Wide_characters_take_two_columns()
    {
        var rows = ScreenText.Rows("\u001b[H" + Rule + "\r\n" + new string('漢', Width / 2) + "next\r\n");
        Assert.Equal(new[] { Rule, new string('漢', Width / 2), "next" }, rows);
    }

    // Text with no rule as wide as MinWidth (a short sample, or no rule at all) is split on its line breaks only.
    [Fact]
    public void Without_a_wide_rule_nothing_wraps()
    {
        var line = new string('x', 300);
        Assert.Equal(new[] { "────", line }, ScreenText.Rows("────\n" + line));
    }

    // What a server sends (ForWire) is rows already, and reads as the same rows again on the client.
    [Fact]
    public void Rows_sent_over_the_link_read_as_the_same_rows()
    {
        var wire = ScreenDialog.ForWire(Permission);
        Assert.Equal(ScreenText.Rows(Permission), ScreenText.Rows(wire));
    }

    // Two full-width rules touching (no line break between them) are not read as one rule twice the width; the frame's
    // last row, the prompt's bottom rule, is a bare one.
    [Fact]
    public void Two_rules_running_together_do_not_double_the_width()
    {
        var frame = "\u001b[H" + Rule + new string('▔', Width) + "  Headline\u001b[K\r\n" + Rule + Rule + "  ❯ \u001b[K\r\n" + Rule;
        Assert.Equal(Width, ScreenText.Width(frame));
    }

    // A huge cursor move is clamped, never an exception or a grid without end.
    [Fact]
    public void A_huge_cursor_move_is_clamped()
    {
        var rows = ScreenText.Rows("\u001b[H" + Rule + "\r\nx\u001b[2147483647Cy\u001b[999999999Bz");
        Assert.Equal((Rule, "x" + new string(' ', Width - 2) + "y"), (rows[0], rows[1]));
    }

    // A bare cursor-home after the last frame (parking the cursor) is not taken for a frame of its own.
    [Fact]
    public void A_bare_home_after_the_frame_is_not_a_frame()
    {
        Assert.Equal(new[] { "1. Yes", "2. No" }, ScreenDialog.Of(Permission + "\u001b[H\u001b[?25l").Value.Options);
    }
}
