using System.Globalization;

namespace Deskbar.Core.Tasks;

// `claude logs` OUTPUT AS THE ROWS A TERMINAL SHOWS (Deskbar task b3d41bb0, 2026-12-15).
//
// WHY. ScreenDialog and ResumeLanding used to take escapes out of `claude logs` and split what was left on '\n'. Measured
// on IT-PC094 the same day (Claude Code 2.1.348) that is not the screen:
//   * A row Claude Code writes to the full width of the terminal (every rule, and rows it pads with spaces to wipe what was
//     there before) is followed by the next row with NO line break: the terminal's autowrap moves the cursor down. So a
//     live permission dialog came out as ONE line, "Do you want to proceed?<spaces>❯ 1. Yes<spaces>2. No", which no reader
//     takes for a dialog; and a 4-option dialog came out as three options, the third and fourth glued together. The
//     account picker's "▔▔▔▔  This session belongs to another account" (rule and headline on one line) is the same thing.
//   * Right-aligned text is placed with ESC[nX ESC[nC (erase, then cursor forward), so taking escapes out also takes out
//     the columns the text was moved across.
//   * `claude logs` prints the session's recent frames one after another, each a full repaint starting with ESC[H (cursor
//     home). A hidden `claude attach` resizes the session (to 120x27 with no console, measured), so the frames before it
//     may have another width and height than the last one, and their rows must not be mixed in.
//
// SO: the last frame is replayed onto a grid the width of the terminal, as a terminal would: printable characters fill
// cells (East Asian wide ones and emoji take two), a character past the last column wraps to the next row (pending wrap,
// so a full row followed by CR LF is still one row), CR and LF and the cursor moves, erases and clears are carried out, and
// every other escape (colours, modes, titles) is skipped. A bare LF counts as CR LF, as the stripped text a server sends
// (ScreenDialog.ForWire) and the tests' samples have it.
//
// THE WIDTH is not in the output, so it is read off the frame: every frame has a rule (the prompt box's bottom rule, a
// dialog's top rule, the dashed rows around a command) drawn across the whole width, and the longest run of rule
// characters that starts a line is that width. Measured on nine sessions at widths 120 and 200: it was the width in every
// one. A shorter rule (one carrying a label, "──── name ─") is never longer than the width. Under MinWidth no rule is taken
// for the width and nothing wraps, which keeps short samples (and text that has no rule) as they were.
public static class ScreenText
{
    /// <summary>A run of rule characters shorter than this is not taken for the terminal's width.</summary>
    public const int MinWidth = 40;

    static readonly HashSet<char> RuleChars = ['─', '╌', '▔', '━', '═', '▁'];

    /// <summary>The screen as the terminal shows it, one row per line, trailing blanks trimmed.</summary>
    public static IReadOnlyList<string> Rows(string screen)
    {
        var frame = LastFrame(screen);
        return Render(frame, Width(frame));
    }

    /// <summary>
    /// The last full repaint in the output: from the last cursor-home that has rows after it (a bare home at the very end,
    /// parking the cursor, is no frame), or all of it when there is none.
    /// </summary>
    static string LastFrame(string screen)
    {
        var end = screen.Length;
        while (end > 0)
        {
            var home = screen.LastIndexOf("\u001b[H", end - 1, StringComparison.Ordinal);
            if (home < 0) break;
            var rest = screen[(home + 3)..];
            if (rest.Contains('\n')) return rest;
            end = home;
        }
        return screen;
    }

    /// <summary>
    /// The terminal's width as the frame's longest leading rule shows it; none (no wrapping) under MinWidth. A run is of
    /// ONE rule character, so a ─ rule running into a ▔ one is not read as one run; and two full-width rules of the same
    /// character running together (twice the width) give way to a shorter bare rule they are a whole multiple of (review of
    /// task b3d41bb0's branch).
    /// </summary>
    public static int Width(string frame)
    {
        var runs = ResumeLanding.StripEscapes(frame).Split('\n')
            .Select(line => line.TrimStart('\r'))
            .Where(line => line.Length > 0 && RuleChars.Contains(line[0]))
            .Select(line => (Run: line.TakeWhile(ch => ch == line[0]).Count(), Line: line.TrimEnd()))
            .Where(rule => rule.Run >= MinWidth)
            .ToList();
        if (runs.Count == 0) return int.MaxValue;
        var longest = runs.Max(rule => rule.Run);
        // Only a bare rule (nothing after it on its line) may stand for the width against a longer run: a labelled rule
        // ("──── name ─") is shorter than the width and may happen to be half of it.
        return runs.Where(rule => rule.Line.Length == rule.Run && longest % rule.Run == 0 && longest / rule.Run >= 2)
            .Select(rule => rule.Run).DefaultIfEmpty(longest).Max();
    }

    /// <summary>How many columns a character takes: two for East Asian wide ones and emoji, none for combining marks.</summary>
    static int Columns(int rune) =>
        rune < 0x300 ? 1
        : WideEmoji.Any(range => rune >= range.From && rune <= range.To) ? 2
        : CharUnicodeInfo.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format ? 0
        : rune is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF or >= 0x3400 and <= 0x4DBF
            or >= 0x4E00 and <= 0x9FFF or >= 0xA000 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF
            or >= 0x20000 and <= 0x3FFFD ? 2
        : 1;

    // The emoji below U+1F300 that terminals (and Claude Code's own width function) draw two columns wide: East Asian
    // Width W in Unicode's table (✅ ❌ ✨ ⭐ ⚡ ⏳ and the like), plus the mahjong, card and enclosed blocks.
    static readonly (int From, int To)[] WideEmoji =
    [
        (0x231A, 0x231B), (0x23E9, 0x23EC), (0x23F0, 0x23F0), (0x23F3, 0x23F3), (0x25FD, 0x25FE), (0x2614, 0x2615),
        (0x2648, 0x2653), (0x267F, 0x267F), (0x2693, 0x2693), (0x26A1, 0x26A1), (0x26AA, 0x26AB), (0x26BD, 0x26BE),
        (0x26C4, 0x26C5), (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA), (0x26F2, 0x26F3), (0x26F5, 0x26F5),
        (0x26FA, 0x26FA), (0x26FD, 0x26FD), (0x2705, 0x2705), (0x270A, 0x270B), (0x2728, 0x2728), (0x274C, 0x274C),
        (0x274E, 0x274E), (0x2753, 0x2755), (0x2757, 0x2757), (0x2795, 0x2797), (0x27B0, 0x27B0), (0x27BF, 0x27BF),
        (0x2B1B, 0x2B1C), (0x2B50, 0x2B50), (0x2B55, 0x2B55), (0x1F000, 0x1F2FF),
    ];

    /// <summary>The most rows and (with no width known) columns the grid takes: a cursor move past them is clamped.</summary>
    const int MostRows = 1000, MostColumns = 2000;

    // Replays the frame onto a grid `width` columns wide (see the header). The grid grows downward as rows are written; a
    // frame of Claude Code's is drawn on the alternate screen and never scrolls, so no row is ever pushed off the top.
    static IReadOnlyList<string> Render(string frame, int width)
    {
        var grid = new List<List<string>>();
        var row = 0;
        var col = 0;

        List<string> Row(int at)
        {
            while (grid.Count <= at) grid.Add([]);
            return grid[at];
        }

        // Sets cell `at` of row `at` to `text`, widening the row with blanks as needed. A wide character's second cell holds
        // "" so the row still joins to its text.
        void Put(int r, int c, string text)
        {
            var cells = Row(r);
            while (cells.Count <= c) cells.Add(" ");
            cells[c] = text;
        }

        void Erase(int r, int from, int count)
        {
            var cells = Row(r);
            Enumerable.Range(from, Math.Max(0, Math.Min(count, cells.Count - from))).ToList().ForEach(c => cells[c] = " ");
        }

        var i = 0;
        while (i < frame.Length)
        {
            var ch = frame[i];
            if (ch == '\u001b')
            {
                i = Escape(frame, i, out var final, out var args);
                // Every move is clamped to the grid (review of task b3d41bb0's branch): a huge count must neither overflow
                // nor grow the grid without end. A move up, down or back from past the last column (pending wrap) starts
                // from the last column, as a terminal's does.
                var n = Math.Min(args.Count > 0 && args[0] > 0 ? args[0] : 1, MostColumns);
                var lastColumn = width == int.MaxValue ? MostColumns - 1 : width - 1;
                switch (final)
                {
                    case 'H' or 'f':
                        row = Math.Clamp((args.Count > 0 ? args[0] : 1) - 1, 0, MostRows - 1);
                        col = Math.Clamp((args.Count > 1 ? args[1] : 1) - 1, 0, lastColumn);
                        break;
                    case 'A': row = Math.Max(0, row - n); col = Math.Min(col, lastColumn); break;
                    case 'B': row = Math.Min(MostRows - 1, row + n); col = Math.Min(col, lastColumn); break;
                    case 'C': col = Math.Min(lastColumn, Math.Min(col, lastColumn) + n); break;
                    case 'D': col = Math.Max(0, Math.Min(col, lastColumn) - n); break;
                    case 'G': col = Math.Clamp(n - 1, 0, lastColumn); break;
                    case 'K': Erase(row, col, int.MaxValue); break;
                    case 'X': Erase(row, col, n); break;
                    case 'J':
                        if (args.Count > 0 && args[0] == 2) grid.Clear();
                        else
                        {
                            Erase(row, col, int.MaxValue);
                            grid.RemoveRange(Math.Min(row + 1, grid.Count), Math.Max(0, grid.Count - row - 1));
                        }
                        break;
                }
                continue;
            }
            if (ch == '\r') col = 0;
            else if (ch == '\n') { row = Math.Min(MostRows - 1, row + 1); col = 0; }
            else if (!char.IsControl(ch))
            {
                var text = char.IsHighSurrogate(ch) && i + 1 < frame.Length && char.IsLowSurrogate(frame[i + 1]) ? frame.Substring(i, 2) : ch.ToString();
                // A lone surrogate (a character cut in two) counts as one column.
                var wide = Columns(text.Length == 2 ? char.ConvertToUtf32(text, 0) : ch);
                if (wide == 0)
                {
                    // A combining mark joins the character before it; at the start of a row it is dropped.
                    var cells = Row(row);
                    if (col > 0 && col <= cells.Count) cells[col - 1] += text;
                }
                else
                {
                    // Pending wrap: the cursor sits past the last column after a full row and moves down only now.
                    if (col + wide > width || col + wide > MostColumns) { row = Math.Min(MostRows - 1, row + 1); col = 0; }
                    Put(row, col, text);
                    if (wide == 2) Put(row, col + 1, "");
                    col += wide;
                }
                i += text.Length;
                continue;
            }
            i++;
        }
        return grid.Select(cells => string.Concat(cells).TrimEnd()).ToList();
    }

    // Reads the escape sequence at `start`: a CSI (ESC [ params final) yields its final character and numeric parameters;
    // an OSC (ESC ] ... BEL or ESC \) and any other escape yield '\0'. Returns the index after the sequence.
    static int Escape(string text, int start, out char final, out IReadOnlyList<int> args)
    {
        final = '\0';
        args = [];
        if (start + 1 >= text.Length) return text.Length;
        var kind = text[start + 1];
        if (kind == '[')
        {
            var end = start + 2;
            while (end < text.Length && text[end] is < '@' or > '~') end++;
            if (end >= text.Length) return text.Length;
            var body = text[(start + 2)..end];
            final = text[end];
            // Private sequences (ESC[?1049h and the like) set modes; none of them moves the cursor.
            if (body.StartsWith('?') || body.StartsWith('>') || body.StartsWith('<') || body.StartsWith('=')) final = '\0';
            else args = body.Split(';').Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList();
            return end + 1;
        }
        if (kind == ']')
        {
            var end = start + 2;
            while (end < text.Length && text[end] != '\u0007' && !(text[end] == '\u001b' && end + 1 < text.Length && text[end + 1] == '\\')) end++;
            return end >= text.Length ? text.Length : text[end] == '\u0007' ? end + 1 : end + 2;
        }
        return start + 2;
    }
}
