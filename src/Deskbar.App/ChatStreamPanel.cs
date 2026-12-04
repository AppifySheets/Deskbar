using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

/// <summary>
/// What the stream remembers outside its elements, so a page that is rebuilt (a new comment redraws the whole page) draws it
/// again as it was: which runs of steps the owner opened, which long messages he opened. Keyed by the item's Id, which stays
/// the same for as long as the item exists (ClaudeChat). Lives as long as the window; holds Ids only, no text.
/// </summary>
internal sealed class ChatStreamState
{
    public HashSet<string> OpenRuns { get; } = new(StringComparer.Ordinal);
    public HashSet<string> OpenMessages { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs of the turn under way that the owner folded by hand: they stay folded (ChatStepsView.Toggle, task e89c5fa8).</summary>
    public HashSet<string> ClosedRuns { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// What the stream needs from the window: its look-up of a link, its flat button and its clock, and the board's lookup
/// that makes a task id in a message a link to that task (task 1789d0e3, MarkdownBlocks "Task ids"; null, ids stay text).
/// </summary>
internal sealed record ChatStreamDeps(ControlTemplate Bare, Action<Uri>? OpenLink, Func<UIElement, string, Action, Button> Button,
    Func<DateTimeOffset> Now, ChatStreamState State, Func<string, CSharpFunctionalExtensions.Maybe<TaskItem>>? TaskOf = null);

// THE PAGE'S CHAT: the thread's comments and the session's messages and steps, in one column, newest at the bottom, in the
// Inbox's colours (ChatThread under InboxLook). Plan: notes/tasks-inbox-steps-plan.md, sections 3 and 4.
//
// IT IS UPDATED IN PLACE, NEVER REBUILT, by Apply. The page is rebuilt whenever the board changes (TasksWindow.Draw: a new
// comment, a status line), and that is rare; the session's transcript changes every few seconds, and rebuilding the page
// for it would lose the scroll place, the open blocks, a draft in the comment box and the keyboard. So a poll comes here:
// each item is matched by its Id with the element drawn for it. A new item gets an element, inserted at its place by time
// (between two comments if that is where it falls); a run of steps whose steps changed updates its own header and rows
// (ChatStepsView.Update); an item that did not change is not touched; an item that left the window (older than the last
// MaxDrawn entries) loses its element. Elements that stay are never moved or re-created, so the keyboard on a step block's
// header and a half-selected message stay where they are. Only a message whose text grew (Claude's text in two lines of one
// API message) is re-created, in the same place.
//
// THE COMMENTS ARE GIVEN, NOT DRAWN HERE: the window draws each comment with its own CommentOf (Edit, Settle, pictures,
// Show more by its own rules) and hands the finished elements over with their moments; this only places them among the
// session's items. A comment is never re-created by a poll.
//
// COST: at most MaxDrawn elements live at once. The bubbles of Claude's messages are markdown boxes (the same
// MarkdownBlocks the comments use) and are the expensive part; a test measures drawing 60 of them (the report states it).
internal sealed class ChatStreamPanel : StackPanel
{
    /// <summary>The Tag of the stream, for the tests.</summary>
    internal const string StreamTag = "chat-stream";

    /// <summary>The Tag of the dim line at the stream's end ("Asleep, a comment wakes it"), for the tests.</summary>
    internal const string NoteTag = "chat-note";

    /// <summary>The Tag of the line at the top that counts what is not drawn, for the tests.</summary>
    internal const string EarlierTag = "chat-earlier";

    readonly ChatStreamDeps deps;
    IReadOnlyList<(string Key, DateTimeOffset At, UIElement Element)> comments;
    bool earlierFolded;
    readonly Dictionary<string, Slot> slots = new(StringComparer.Ordinal);
    Button? earlierButton;
    TextBlock? earlierWords;
    TextBlock? noteLine;
    // How many times "N earlier" was pressed: each shows MaxDrawn more of the session's items (tester finding M2).
    int pages;
    (IReadOnlyList<ChatItem> Items, string? Note, bool Live, ChatProgress? Progress) last = ([], null, true, null);

    public ChatStreamPanel(ChatStreamDeps deps, IReadOnlyList<(string Key, DateTimeOffset At, UIElement Element)> comments, bool earlierFolded)
    {
        this.deps = deps;
        this.comments = comments;
        this.earlierFolded = earlierFolded;
        Tag = StreamTag;
    }

    /// <summary>
    /// The thread's comments as the page was drawn this time: the window draws them afresh with every rebuild of the page
    /// (CommentOf), and this panel outlives the rebuild (TasksWindow.Transcript.cs moves it into the new page), so the next
    /// <see cref="Apply"/> swaps the comments' elements for the new ones and leaves every item of the session as it is.
    /// </summary>
    public void SetComments(IReadOnlyList<(string Key, DateTimeOffset At, UIElement Element)> comments, bool earlierFolded)
    {
        this.comments = comments;
        this.earlierFolded = earlierFolded;
    }

    /// <summary>For the tests: the keys of the drawn entries, in order.</summary>
    internal IReadOnlyList<string> Keys { get; private set; } = [];

    /// <summary>For the tests: how many elements Apply has created in all (an in-place update creates none).</summary>
    internal int Created { get; private set; }

    /// <summary>
    /// Brings the stream to the session's items as they are now, with an optional dim line at its end ("Asleep, a comment wakes it").
    /// Draws what is new, updates what changed, drops what left the window, and touches nothing else.
    /// </summary>
    /// <param name="live">
    /// Whether the session runs. Only then can the newest run have a step still running; for an ended session, or an older
    /// run, a step with no result says so (ChatStepsView.Update, tester finding M3).
    /// </param>
    /// <param name="progress">
    /// The turn as the transcript tells it (task e89c5fa8). While a live session's turn is under way, the newest run of steps
    /// that belongs to it is drawn open (ChatStepsView `turn`), so each step shows as it happens.
    /// </param>
    public void Apply(IReadOnlyList<ChatItem> items, string? note = null, bool live = true, ChatProgress? progress = null)
    {
        last = (items, note, live, progress);
        var view = ClaudeChatStream.Build(items, comments.Select(c => new StreamComment(c.Key, c.At)).ToList(), earlierFolded,
            ClaudeChatStream.MaxDrawn * (1 + pages));
        var newestRun = view.Entries.LastOrDefault(e => e.Item is ChatSteps)?.Key;
        var commentOf = comments.ToDictionary(c => c.Key, c => c.Element, StringComparer.Ordinal);
        var wanted = new List<Slot>();
        var signs = Signs(view.Entries);
        using (ChatThread.Using(ChatThread.InboxLook))
            foreach (var entry in view.Entries)
            {
                var sign = signs.GetValueOrDefault(entry.Key, BubbleSign.Named);
                var running = live && entry.Key == newestRun;
                // The newest run is the turn's only when it began after the turn did: a turn that has not taken a step yet
                // (Claude still thinking about the prompt) leaves the previous turn's run folded.
                var turn = running && progress is { Working: true } p && (p.Since.HasNoValue || entry.At >= p.Since.Value);
                if (slots.TryGetValue(entry.Key, out var slot))
                {
                    if (entry.Item is { } item)
                    {
                        if (!Same(slot.Item, item)) Refresh(slot, item, running, turn);
                        else if ((slot.Running != running || slot.Turn != turn) && slot.Element is ChatStepsView block && item is ChatSteps run)
                        {
                            // The run did not change, but its session ended, a newer run came or its turn ended: its unfinished
                            // steps change words, and a run that was open for its turn folds.
                            block.Update(run, running, turn);
                            slot.Running = running;
                            slot.Turn = turn;
                        }
                    }
                    else slot.Element = commentOf[entry.Key];
                }
                else
                {
                    slot = entry.Item is { } created ? Create(entry, created, running, turn) : new Slot(entry.Key, entry.At, commentOf[entry.Key], null);
                    slots[entry.Key] = slot;
                }
                // A message joined by the next one, or no longer joined, is signed again where it is (Signs).
                if (entry.Item is ChatMessage && slot.Sign != sign && slot.Element is FrameworkElement signedRow)
                {
                    ChatThread.Sign(signedRow, sign);
                    slot.Sign = sign;
                }
                wanted.Add(slot);
            }
        var keep = wanted.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in slots.Keys.Where(k => !keep.Contains(k)).ToList()) slots.Remove(gone);
        Keys = wanted.Select(s => s.Key).ToList();

        // The children, in order: the "N earlier" line, then each entry (a day line first when the day changes), then the note.
        var desired = new List<UIElement>();
        if (view.Earlier > 0)
        {
            earlierButton ??= EarlierButton();
            var more = Math.Min(ClaudeChatStream.MaxDrawn, view.Earlier);
            earlierWords!.Text = (view.Earlier == 1 ? "1 earlier message or step not shown" : $"{view.Earlier} earlier messages and steps not shown")
                + $" · show {more} more";
            desired.Add(earlierButton);
        }
        DateTime? day = null;
        using (ChatThread.Using(ChatThread.InboxLook))
            foreach (var slot in wanted)
            {
                var local = slot.At.ToLocalTime().Date;
                if (day != local)
                {
                    var words = TasksBoard.DayOf(local, deps.Now().ToLocalTime().Date);
                    slot.DayLine = slot.DayLine is { } line && line.Text == words ? line : ChatThread.DayLine(words);
                    desired.Add(slot.DayLine);
                }
                else slot.DayLine = null;
                day = local;
                desired.Add(slot.Element);
            }
        if (note is { Length: > 0 })
        {
            noteLine ??= Dim(NoteTag);
            noteLine.Text = note;
            desired.Add(noteLine);
        }
        Reconcile(desired);
    }

    sealed class Slot(string key, DateTimeOffset at, UIElement element, ChatItem? item)
    {
        public string Key { get; } = key;
        public DateTimeOffset At { get; } = at;
        public UIElement Element { get; set; } = element;
        public ChatItem? Item { get; set; } = item;
        public TextBlock? DayLine { get; set; }
        /// <summary>For a run of steps: whether it was drawn as the newest run of a live session (its unfinished steps "running").</summary>
        public bool Running { get; set; }
        /// <summary>For a run of steps: whether it was drawn as the run of the turn under way (open by itself, task e89c5fa8).</summary>
        public bool Turn { get; set; }
        /// <summary>How a message's line is signed as drawn (see Signs); every message is drawn named.</summary>
        public BubbleSign Sign { get; set; } = BubbleSign.Named;
    }

    // A RUN OF ONE AUTHOR'S MESSAGES NAMES THE AUTHOR ONCE, under its last (task 85218923, the rule ChatThread.Grouped keeps
    // for the comments), and shares one time with it when they came close together (task da1e1188, "you and time, both can
    // be merged"): the signs of the session's messages whose next entry is a message of the same role on the same day,
    // Bare when that next one falls in its stretch, Timed when it starts a new one (ChatThread.SignsOf, the rule the
    // threads use, so the two split a run alike). A message missing here is Named.
    // A marker or a comment between them ends the run (TasksWindow.GroupedInStream groups the comments); a run of STEPS does
    // not (task ac1ebd57, "make these more compact"): folded, it is one dim line, and Claude's answer after its own steps
    // is the same author still talking, so "Claude · 11:13" is not written twice around it. A message that a new one joins
    // is signed again in place (ChatThread.Sign), so nothing is re-created for it.
    internal static Dictionary<string, BubbleSign> Signs(IReadOnlyList<StreamEntry> entries) =>
        Joined(entries.Where(e => e.Item is not ChatSteps).ToList());

    // Signs' pairs, on the entries with the runs of steps taken out.
    static Dictionary<string, BubbleSign> Joined(IReadOnlyList<StreamEntry> talk)
    {
        var signs = ChatThread.SignsOf(talk.Select((entry, index) =>
            (JoinsNext: index < talk.Count - 1 && Joins(entry, talk[index + 1]), entry.At)).ToArray());
        return talk.Select((entry, index) => (entry.Key, Sign: signs[index]))
            .Where(p => p.Sign != BubbleSign.Named)
            .ToDictionary(p => p.Key, p => p.Sign, StringComparer.Ordinal);
    }

    // Two neighbouring entries are one run: both the session's messages, of one role (and, for another session's
    // messages, from the same session), on the same day.
    // A closing reply after a question (AfterAsk) joins nothing: folded it is a dim event line, which is never signed.
    static bool Joins(StreamEntry entry, StreamEntry next) =>
        entry.Item is ChatMessage { AfterAsk: false } a && next.Item is ChatMessage { AfterAsk: false } b && a.Role == b.Role && a.From == b.From
        && entry.At.ToLocalTime().Date == next.At.ToLocalTime().Date;

    // Whether the drawn item and the new one say the same: a run by its steps (the list is a new object every snapshot), the
    // rest by value.
    static bool Same(ChatItem? drawn, ChatItem now) =>
        drawn is ChatSteps a && now is ChatSteps b
            ? a.Steps.Count == b.Steps.Count && a.Steps.Zip(b.Steps).All(p => p.First == p.Second)
            : Equals(drawn, now);

    Slot Create(StreamEntry entry, ChatItem item, bool running, bool turn)
    {
        Created++;
        var element = item switch
        {
            ChatSteps run => new ChatStepsView(run, deps, running, turn),
            ChatMessage message => MessageOf(message),
            ChatMarker marker => MarkerOf(marker),
            _ => (UIElement)new Border(),
        };
        return new Slot(entry.Key, entry.At, element, item) { Running = running, Turn = turn };
    }

    // A run is updated where it is; a message whose text grew is re-created in the same place (the element is swapped in
    // Reconcile's pass, which sees the new instance).
    void Refresh(Slot slot, ChatItem item, bool running, bool turn)
    {
        if (slot.Element is ChatStepsView view && item is ChatSteps run)
        {
            view.Update(run, running, turn);
            slot.Running = running;
            slot.Turn = turn;
        }
        // A marker is re-created too: a keep-warm line's count can change under the same key (task 86b48f4a), when the
        // cap on drawn items cuts the oldest rounds of a folded run off.
        else if (item is ChatMessage or ChatMarker)
        {
            // Drawn named, as every new message is; Apply signs it again if a run holds it.
            if (item is ChatMessage) slot.Sign = BubbleSign.Named;
            var index = Children.IndexOf(slot.Element);
            var fresh = item is ChatMessage message ? MessageOf(message) : MarkerOf((ChatMarker)item);
            Created++;
            if (index >= 0)
            {
                Children.RemoveAt(index);
                Children.Insert(index, fresh);
            }
            slot.Element = fresh;
        }
        slot.Item = item;
    }

    // Removes what is no longer wanted, inserts what is new at its place. Surviving elements are never moved: if their
    // order changed (it should not), the stream is laid out again from scratch.
    void Reconcile(List<UIElement> desired)
    {
        var wanted = desired.ToHashSet();
        for (var i = Children.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Children[i])) Children.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Children.Count && ReferenceEquals(Children[i], desired[i])) continue;
            if (Children.Contains(desired[i]))
            {
                Children.Clear();
                desired.ForEach(e => Children.Add(e));
                return;
            }
            Children.Insert(i, desired[i]);
        }
    }

    // "N earlier messages and steps not shown · show 60 more": a button, so no item of the session is out of reach. A press
    // draws one more page of the older items above the ones shown, and the page keeps what the owner was looking at: the
    // scroll offset moves by what the stream grew above it.
    Button EarlierButton()
    {
        earlierWords = new TextBlock { FontSize = InboxLook.ChatSmall, Foreground = InboxLook.Ink2, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var button = deps.Button(earlierWords, "Show earlier", ShowMoreEarlier);
        button.Tag = EarlierTag;
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.Margin = new Thickness(0, 2, 0, 6);
        return button;
    }

    void ShowMoreEarlier()
    {
        var scroller = FindScroller();
        var below = scroller is null ? 0 : scroller.ExtentHeight - scroller.VerticalOffset;
        pages++;
        Apply(last.Items, last.Note, last.Live, last.Progress);
        if (scroller is null) return;
        scroller.UpdateLayout();
        scroller.ScrollToVerticalOffset(Math.Max(0, scroller.ExtentHeight - below));
    }

    ScrollViewer? FindScroller()
    {
        DependencyObject? at = this;
        while (at is not null and not ScrollViewer) at = VisualTreeHelper.GetParent(at) ?? LogicalTreeHelper.GetParent(at);
        return at as ScrollViewer;
    }

    TextBlock Dim(string tag) => new()
    {
        Tag = tag,
        FontSize = InboxLook.ChatSmall,
        Foreground = InboxLook.Ink3,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 6),
    };

    // ---- a message ---------------------------------------------------------------------------------------------------

    // The owner's message on the right, Claude's on the left, as the comments are (ChatThread.Message), with the same
    // markdown and the same snug width, and every message in full: only one past about forty lines is cut, with "Show all"\n    // (FullBubble). "Show all" opens in place, by this
    // stream's own state, and does not redraw the page the way a comment's does.
    UIElement MessageOf(ChatMessage message) =>
        message.AfterAsk && !deps.State.OpenMessages.Contains(AfterAskKey(message)) ? FoldedReplyOf(message) : BubbleOf(message);

    /// <summary>The Tag of a folded closing reply's line, for the tests.</summary>
    internal const string FoldedReplyTag = "chat-folded-reply";

    // The stream state's key for a folded reply the owner opened with Show. Apart from the message's own Id, which
    // OpenMessages already holds for a bubble opened past the forty-line guard.
    static string AfterAskKey(ChatMessage message) => "after-ask:" + message.Id;

    // THE CLOSING REPLY AFTER A QUESTION, FOLDED (ClaudeChatStream.MarkAfterAsk, task 17facd3c): one dim centred line like
    // Deskbar's own events, "Claude's reply after the question above", with Show. Show opens it for good (the stream state
    // remembers it across redraws) and swaps the line for the full bubble in place, as Refresh swaps a message whose text grew.
    UIElement FoldedReplyOf(ChatMessage message)
    {
        var at = message.At.HasValue ? message.At.Value.ToLocalTime() : (DateTimeOffset?)null;
        const string words = "Claude's reply after the question above";
        var view = new TaskCommentView(Guid.Empty, "Claude", true, at?.ToString("HH:mm") ?? "", words) { Who = CommentAuthor.Claude, Time = at?.ToString("HH:mm") ?? "" };
        var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        line.Children.Add(new TextBlock
        {
            Text = at is null ? words : $"{words} · {view.Time}", FontSize = InboxLook.ChatSmall, Foreground = InboxLook.Ink3,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        });
        var show = deps.Button(new TextBlock { Text = "Show", FontSize = InboxLook.ChatSmall, Foreground = InboxLook.Ink2 }, "Show Claude's reply", () =>
        {
            deps.State.OpenMessages.Add(AfterAskKey(message));
            if (slots.TryGetValue(message.Id, out var slot) && slot.Item is ChatMessage drawn) Refresh(slot, drawn, slot.Running, slot.Turn);
        });
        show.Margin = new Thickness(6, 0, 0, 0);
        show.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(show);
        line.ToolTip = "The session ended its turn with a reply after asking you on the board. It mostly says the question again, "
            + "so it is folded. Show opens it.";
        var element = ChatThread.Event(view, line, timeInBody: true, []);
        element.Tag = FoldedReplyTag;
        return element;
    }

    // A message drawn in full, as a bubble.
    UIElement BubbleOf(ChatMessage message)
    {
        var mine = message.Role == ChatRole.User;
        var at = message.At.HasValue ? message.At.Value.ToLocalTime() : (DateTimeOffset?)null;
        // Another Claude session's message (task daf3b1b2, the terminal's "Message from @name"): on Claude's side, in
        // Claude's colours, signed with that session's name so it does not read as this session's own words.
        var author = message.Role switch
        {
            ChatRole.User => "you",
            ChatRole.Peer => PeerName(message.From),
            _ => "Claude",
        };
        var view = new TaskCommentView(Guid.Empty, author, !mine, at?.ToString("HH:mm") ?? "", message.Text)
        {
            Who = mine ? CommentAuthor.You : CommentAuthor.Claude,
            Time = at?.ToString("HH:mm") ?? "",
            FullWhen = at?.ToString("d MMM yyyy HH:mm") ?? "",
            At = message.At.HasValue ? message.At.Value : default,
        };
        var parts = new StackPanel();
        if (message.Text.Trim().Length > 0)
        {
            var document = MarkdownBlocks.Render(message.Text, deps.OpenLink, taskOf: deps.TaskOf);
            InboxLook.Reading(document, InboxLook.ChatText);
            document.Foreground = InboxLook.ReadInk;
            var body = new RichTextBox
            {
                Document = document,
                IsReadOnly = true,
                IsDocumentEnabled = true,
                Template = deps.Bare,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = InboxLook.Ink,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 1, 0, 0),
                Focusable = true,
                Cursor = System.Windows.Input.Cursors.Arrow,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            ChatThread.FitWidth(body);
            // IN FULL (the owner, 2026-11-27): no clip to three lines, no inner scroll; only a message taller than about
            // forty lines is cut, with "Show all" under it (FullBubble.Guard), opened for good by the stream's state.
            var showAll = FullBubble.Guard(body, InboxLook.ChatText, deps.State.OpenMessages, message.Id, deps.Button);
            parts.Children.Add(body);
            parts.Children.Add(showAll);
        }
        if (message.Images > 0)
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 1) };
            chip.Children.Add(InboxMarks.Icon("image", 13, InboxLook.Ink3));
            chip.Children.Add(new TextBlock
            {
                Text = message.Images == 1 ? "1 picture" : $"{message.Images} pictures", FontSize = InboxLook.ChatSmall, Foreground = InboxLook.Ink3,
                Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            });
            parts.Children.Add(chip);
        }
        if (message.IsError) AutomationProperties.SetHelpText(parts, "Claude Code's own message about an error");
        if (message.Role == ChatRole.Peer)
        {
            var whole = message.From.Length > 0 ? $"A message from another Claude session, {message.From}" : "A message from another Claude session";
            AutomationProperties.SetHelpText(parts, whole);
            parts.ToolTip = whole;
        }
        return ChatThread.Message(view, parts, []);
    }

    // The name under another session's message: "from <its title>", cut so a long task title does not fill the line.
    internal static string PeerName(string from)
    {
        const int max = 40;
        var name = from.Trim();
        return name.Length == 0 ? "another session"
            : "from " + (name.Length <= max ? name : name[..max].TrimEnd() + "…");
    }

    // A break in the chat, a dim centred line like Deskbar's own events.
    UIElement MarkerOf(ChatMarker marker)
    {
        var at = marker.At.HasValue ? marker.At.Value.ToLocalTime() : (DateTimeOffset?)null;
        var words = marker.Kind switch
        {
            ChatMarkerKind.Compacted => "Claude's memory of this chat was shortened",
            ChatMarkerKind.KeptWarm => marker.Rounds > 1 ? $"{marker.Rounds} keep-warm pings received" : "Keep-warm ping received",
            _ => "You stopped Claude",
        };
        var view = new TaskCommentView(Guid.Empty, "Deskbar", false, "", words) { Who = CommentAuthor.Deskbar, Time = at?.ToString("HH:mm") ?? "" };
        // Rounds folded into one line say when the first came: "6 keep-warm pings received · 18:21 to 22:32".
        var since = marker.Since.HasValue ? marker.Since.Value.ToLocalTime().ToString("HH:mm") + " to " : "";
        var body = new TextBlock
        {
            Text = at is null ? words : $"{words} · {since}{view.Time}", FontSize = InboxLook.ChatSmall, Foreground = InboxLook.Ink3,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
        };
        // A keep-warm line explains itself on hover (task 86b48f4a): the word "ping" alone does not say what it was for.
        if (marker.Kind == ChatMarkerKind.KeptWarm)
            body.ToolTip = "While the task waited, Deskbar asked the session for a one-word reply now and then, so its prompt cache "
                + "stayed warm and its next real turn is cheap. Claude's \"OK\" replies are not shown.";
        return ChatThread.Event(view, body, timeInBody: true, []);
    }
}
