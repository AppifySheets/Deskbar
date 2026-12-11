using CSharpFunctionalExtensions;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE "/" LIST UNDER A TEXT BOX (task 3a872301; Petre: "let me do a /skill in the workspace selected", and, pointing at
// the bar's add box, "why not within the textbox?"). While the box's text is "/" and the start of a name, with the caret
// in it, a list under the box shows the Claude Code skills that match (ClaudeSkills.Query and Match). The skills come
// from Claude Code (SkillCatalog, ClaudeSkillProbe), never from Deskbar reading folders itself: Petre, "so that we
// don't invent skills". Until the first answer for a folder arrives (about 3 s) the list says it is reading.
//
// Keys, read ahead of the box's own (the box's owner attaches this before its own PreviewKeyDown):
//   * Down and Up move the pick; Tab or Enter puts "/<skill> " in the box, caret after the space, for the arguments.
//   * Ctrl+Enter puts the pick in the box and lets the key go on to the box's owner: an add box asks for the workspace
//     (task 6184e8bf) and then only adds the task, since Ctrl+Enter there adds without starting Claude (task 64c9eb8f;
//     Enter is the add-and-start key now: "/ref", Enter, Enter, Enter starts /refresh-pr); a comment box posts.
//   * Esc closes the list and nothing else (the box keeps its text); it stays closed until the text changes.
// A click on a row picks it. The rows take no keyboard focus, so the caret stays in the box.
//
// Everything else is the box's: a space after the name, or any text that is not "/name", closes the list.
//
// THE "@" LIST (task 3c321bab, "let @browser and maybe other @ commands be available in the chat"). A box given `mentions`
// (the comment boxes) also lists, while "@" and the start of a name is typed anywhere in it (ClaudeMentions.Query), what
// a comment can mention: @browser and the subagents Claude Code lists where the task's session works. Same popup, same
// keys; a pick puts "@name " in place of what was typed. `mode` says which list is showing, and moving from one to the
// other reopens the list with the other's choices.
sealed class SkillCompletion
{
    /// <summary>The colours and size the list is drawn in, the box's own.</summary>
    public sealed record Look(Brush Fill, Brush Edge, Brush Ink, Brush DimInk, Brush PickedFill);

    /// <summary>A comment box's words (task 29bdd158): its list is the repo the task's session works in.</summary>
    public const string CommentAsking = "Asking Claude Code for this task's skills…";

    /// <summary>A comment box's words when the session's repo has no skills, or the task has no session.</summary>
    public const string CommentNone = "No skills here: this task's session repo has none in .claude/skills";

    // The "@" list's words while Claude Code is asked, and when the task has no session to mention anything to.
    const string MentionsAsking = "Asking Claude Code for this task's subagents…";
    const string MentionsNone = "Nothing to mention: this task has no Claude session";

    // Rows shown before the list scrolls.
    const int VisibleRows = 10;

    readonly TextBox box;
    readonly Func<Task<IReadOnlyList<SkillChoice>>> source;
    // The "@" list's choices (task 3c321bab); none, "@" opens nothing.
    readonly Func<Task<IReadOnlyList<SkillChoice>>>? mentions;
    // Which list is showing: '/' for skills, '@' for mentions.
    char mode = '/';
    readonly Func<bool> enabled;
    readonly Look look;
    readonly Popup popup;
    readonly StackPanel rows = new();
    readonly ScrollViewer scroller;

    // The list as Claude Code gave it for this opening; null while it is being read.
    IReadOnlyList<SkillChoice>? all;
    // Bumped at each opening, so an answer for an earlier one (another workspace's) is dropped.
    int opening;
    IReadOnlyList<SkillChoice> shown = [];
    int picked;
    // The text Esc closed the list on; the list stays shut until the text is something else.
    string? dismissed;

    // What the list says while Claude Code is asked, and when the folders have no skills of their own. The add box's words
    // name the workspace; a comment box's name the task (task 29bdd158), whose list is its session's repo.
    readonly string asking;
    readonly string none;

    public SkillCompletion(TextBox box, Func<Task<IReadOnlyList<SkillChoice>>> source, Func<bool> enabled, Look look,
        string asking = "Asking Claude Code for this workspace's skills…",
        string none = "No skills of this workspace's own repos (their .claude/skills)",
        Func<Task<IReadOnlyList<SkillChoice>>>? mentions = null)
    {
        this.mentions = mentions;
        this.asking = asking;
        this.none = none;
        this.box = box;
        this.source = source;
        this.enabled = enabled;
        this.look = look;
        scroller = new ScrollViewer
        {
            Content = rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        popup = new Popup
        {
            PlacementTarget = box,
            Placement = PlacementMode.Bottom,
            // WPF flips the list above the box when there is no room under it (a bar docked at the bottom).
            StaysOpen = true,
            AllowsTransparency = false,
            Focusable = false,
            Child = new Border
            {
                Background = look.Fill,
                BorderBrush = look.Edge,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(0, 2, 0, 2),
                Child = scroller,
            },
        };
        box.PreviewKeyDown += OnKey;
        box.TextChanged += (_, _) => Refresh();
        // The caret moving (a click, Home, the arrows) can take it out of the name, which closes the list.
        box.SelectionChanged += (_, _) => Refresh();
        box.LostKeyboardFocus += (_, _) => Close();
        box.IsVisibleChanged += (_, _) =>
        {
            if (!box.IsVisible) Close();
        };
    }

    /// <summary>Whether the list is showing (for the tests).</summary>
    public bool IsOpen => popup.IsOpen;

    /// <summary>The names the list shows, in order, without their "/" or "@" (for the tests).</summary>
    public IReadOnlyList<string> Shown => shown.Select(s => s.Name).ToList();

    /// <summary>The list's own window, 0 while it has none (for the tests: where it sits in the topmost band).</summary>
    public nint Handle =>
        popup.Child is not null && PresentationSource.FromVisual(popup.Child) is System.Windows.Interop.HwndSource source
            ? source.Handle
            : 0;

    // What is typed at the caret, and in which list: a skill's "/name" at the start of the box first, else a mention's
    // "@name" anywhere, when this box has mentions. None, neither is being typed.
    Maybe<(char Mode, string Query)> Typed() =>
        ClaudeSkills.Query(box.Text, box.CaretIndex).Map(q => ('/', q)) is { HasValue: true } skill
            ? skill
            : mentions is null
                ? Maybe<(char, string)>.None
                : ClaudeMentions.Query(box.Text, box.CaretIndex).Map(q => ('@', q));

    /// <summary>Closes the list as Esc does, keeping the text; whether it was open (the tasks panel's own Esc asks first).</summary>
    public bool Dismiss()
    {
        if (!popup.IsOpen) return false;
        dismissed = box.Text;
        Close();
        return true;
    }

    void Refresh()
    {
        if (dismissed is not null && box.Text != dismissed) dismissed = null;
        var typed = Typed();
        if (typed.HasNoValue || dismissed is not null || !enabled() || !box.IsKeyboardFocusWithin)
        {
            Close();
            return;
        }
        // Moving from a "/" name to an "@" one (or back) shows the other list, asked afresh.
        if (!popup.IsOpen || typed.Value.Mode != mode) Open(typed.Value.Mode);
        Paint(typed.Value.Query);
    }

    void Open(char kind)
    {
        mode = kind;
        all = null;
        var mine = ++opening;
        popup.MinWidth = box.ActualWidth;
        popup.MaxWidth = Math.Max(box.ActualWidth, 260);
        // LIFTED LIKE A TOOLTIP WHILE OPEN (Deskbar task 4fb07c0a, "no skill shows up": /iam-check-data typed in a task
        // page's comment box in the panel, no list). The popup has no owner window, so the panel's and the bar's 1 s
        // climb to the top of the band (their ReclaimTopmost) covered it within a second of it opening. Tracked, it is
        // put back above them right after each climb (OwnToolTips.Lift); untracked again in Close.
        OwnToolTips.Track(popup);
        popup.IsOpen = true;
        _ = Load(mine);
    }

    async Task Load(int mine)
    {
        IReadOnlyList<SkillChoice> answer;
        try
        {
            answer = await (mode == '@' && mentions is not null ? mentions() : source());
        }
        catch (Exception e)
        {
            // The catalog answers failures as an empty list; anything that still throws is traced and shown as none.
            ClickTrace.Write($"skills: the list failed: {e.Message}");
            answer = [];
        }
        // The await came back on the box's dispatcher (it was started there). A later opening owns the list now.
        if (mine != opening || !popup.IsOpen) return;
        all = answer;
        Typed().Where(t => t.Mode == mode).Tap(t => Paint(t.Query));
    }

    void Close()
    {
        if (!popup.IsOpen) return;
        popup.IsOpen = false;
        OwnToolTips.Untrack(popup);
        opening++;
        shown = [];
    }

    void Paint(string query)
    {
        rows.Children.Clear();
        if (all is null)
        {
            shown = [];
            rows.Children.Add(Note(mode == '@' ? MentionsAsking : asking));
            return;
        }
        var before = shown.ElementAtOrDefault(picked)?.Name;
        shown = mode == '@' ? ClaudeMentions.Match(all, query) : ClaudeSkills.Match(all, query);
        // The pick stays on the same skill while it still matches, else goes to the best match.
        picked = Math.Max(0, shown.Select(s => s.Name).ToList().IndexOf(before ?? ""));
        if (shown.Count == 0)
        {
            rows.Children.Add(Note(mode == '@'
                ? all.Count == 0 ? MentionsNone : $"Nothing to mention matches @{query}"
                : all.Count == 0 ? none : $"No skill matches /{query}"));
            return;
        }
        shown.Select(Row).ToList().ForEach(row => rows.Children.Add(row));
        scroller.MaxHeight = VisibleRows * (box.FontSize * 1.5 + 2);
        ShowPicked();
    }

    TextBlock Note(string text) =>
        new()
        {
            Text = text,
            Foreground = look.DimInk,
            FontSize = box.FontSize,
            Margin = new Thickness(6, 2, 6, 2),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

    // A row: "/name" (or "@name" in the mention list), then, for a project's skill, the repos that have it, dimmed.
    Border Row(SkillChoice skill, int index)
    {
        var text = new TextBlock { FontSize = box.FontSize, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines.Add(new System.Windows.Documents.Run(mode + skill.Name) { Foreground = look.Ink });
        if (skill.Folders.Count > 0)
            text.Inlines.Add(new System.Windows.Documents.Run("  " + string.Join(", ", skill.Folders.Select(Leaf)))
                { Foreground = look.DimInk });
        var row = new Border
        {
            Child = text,
            Padding = new Thickness(6, 1, 6, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Tag = skill.Name,
        };
        row.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            picked = index;
            Pick();
        };
        return row;
    }

    static string Leaf(string folder) => Path.GetFileName(folder.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : folder;

    void ShowPicked()
    {
        rows.Children.OfType<Border>().Select((row, i) => (row, i)).ToList()
            .ForEach(x => x.row.Background = x.i == picked ? look.PickedFill : Brushes.Transparent);
        if (rows.Children.OfType<Border>().ElementAtOrDefault(picked) is { } current) current.BringIntoView();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (!popup.IsOpen) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Down when shown.Count > 0:
                picked = Math.Min(picked + 1, shown.Count - 1);
                ShowPicked();
                e.Handled = true;
                break;
            case Key.Up when shown.Count > 0:
                picked = Math.Max(picked - 1, 0);
                ShowPicked();
                e.Handled = true;
                break;
            case Key.Tab when shown.Count > 0:
            case Key.Enter when shown.Count > 0 && !ctrl && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                Pick();
                e.Handled = true;
                break;
            // Ctrl+Enter: the pick goes in, and the key goes on to the box's owner (an add box adds, a comment box posts).
            case Key.Enter when shown.Count > 0 && ctrl:
                Pick();
                break;
            case Key.Escape:
                dismissed = box.Text;
                Close();
                e.Handled = true;
                break;
        }
    }

    void Pick()
    {
        if (shown.ElementAtOrDefault(picked) is not { } skill) return;
        var (text, caret) = mode == '@'
            ? ClaudeMentions.Complete(box.Text, box.CaretIndex, skill.Name)
            : ClaudeSkills.Complete(box.Text, box.CaretIndex, skill.Name);
        Close();
        box.Text = text;
        box.CaretIndex = caret;
    }
}
