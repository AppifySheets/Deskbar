using System.Windows.Controls;
using System.Windows.Documents;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Deskbar task f5010c42 (the owner, with a picture of the docked manager page: "i see this every time i restart deskbar in
// the manager session"). After a restart the page showed only the owner's own messages of the day, none of the manager's
// replies between them. These tests walk the start-up path: the docked panel left open (AppState.ManagerDockOpen), the App
// handing the board its window and reopening it (DockManager, RestoreManager), today's manager known with its transcript.
public partial class TasksBoardTests
{
    static bool DockSays(DockedManager d, string text) =>
        Inside(d.Window.InboxPageContent!).OfType<RichTextBox>()
            .Any(box => new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void A_manager_panel_restored_at_start_shows_the_managers_replies() => StaThread.Run(() =>
    {
        var transcript = new FakeTranscript();
        transcript.Add(ClaudeSaid("Yes, it is there.", 5));
        var fake = new ManagerFake();
        using var t = BuildWithManager(fake, () => new ChatSource(ChatSourceKind.Live, "C:\\made\\up\\manager.jsonl", "5a1e0c2b"), TranscriptPath);
        using var d = DockManager(t);
        d.Window.TranscriptInline = true;
        d.Window.TranscriptTimer = t.Timers.Start;
        d.Window.TranscriptReader = () => transcript.Read;

        t.Controller.RestoreManager();

        Assert.True(d.Window.ManagerPageShown);
        Assert.True(DockSays(d, "Yes, it is there."));
    });

    // The same, with the reads off the UI thread as in the app (RunTranscriptRead posts each result back).
    [Fact]
    public void A_manager_panel_restored_at_start_shows_the_replies_read_off_the_UI_thread() => StaThread.Run(() =>
    {
        var transcript = new FakeTranscript();
        transcript.Add(ClaudeSaid("Yes, it is there.", 5));
        var fake = new ManagerFake();
        using var t = BuildWithManager(fake, () => new ChatSource(ChatSourceKind.Live, "C:\\made\\up\\manager.jsonl", "5a1e0c2b"), TranscriptPath);
        using var d = DockManager(t);
        d.Window.TranscriptTimer = t.Timers.Start;
        d.Window.TranscriptReader = () => transcript.Read;

        t.Controller.RestoreManager();
        PumpUntil(d.Window, () => DockSays(d, "Yes, it is there."));

        Assert.True(DockSays(d, "Yes, it is there."));
    });

    // Right after a start Deskbar has not listed its sessions yet, so a manager that is running reads as Ended, which the
    // poll reads only once. A first read that failed (the file busy, a reader that threw) used to count as that once: the
    // page then showed the owner's messages and none of the replies until the session list said the manager ran. A read
    // that got nothing is tried again at the next tick.
    [Fact]
    public void A_failed_first_read_of_an_ended_manager_is_tried_again() => StaThread.Run(() =>
    {
        var transcript = new FakeTranscript();
        transcript.Add(ClaudeSaid("Yes, it is there.", 5));
        var fails = 1;
        var fake = new ManagerFake();
        using var t = BuildWithManager(fake, () => new ChatSource(ChatSourceKind.Ended, "C:\\made\\up\\manager.jsonl", "5a1e0c2b"), TranscriptPath);
        using var d = DockManager(t);
        d.Window.TranscriptInline = true;
        d.Window.TranscriptTimer = t.Timers.Start;
        d.Window.TranscriptReader = () => path => fails-- > 0 ? throw new InvalidOperationException("busy") : transcript.Read(path);

        t.Controller.RestoreManager();
        Assert.False(DockSays(d, "Yes, it is there."));
        t.Timers.FireAll();

        Assert.True(DockSays(d, "Yes, it is there."));
    });

    // The docked page traces what it followed, what each read got and which way it drew, so the next time it shows no
    // replies the trace says why. Each line once: a redraw with the same answer adds none.
    [Fact]
    public void The_docked_manager_page_traces_its_source_its_reads_and_its_draw() => StaThread.Run(() =>
    {
        var transcript = new FakeTranscript();
        transcript.Add(ClaudeSaid("Yes, it is there.", 5));
        var fails = 1;
        var lines = new List<string>();
        var fake = new ManagerFake();
        using var t = BuildWithManager(fake, () => new ChatSource(ChatSourceKind.Ended, "C:\\made\\up\\manager.jsonl", "5a1e0c2b"), TranscriptPath);
        using var d = DockManager(t);
        d.Window.TraceLine = lines.Add;
        d.Window.TranscriptInline = true;
        d.Window.TranscriptTimer = t.Timers.Start;
        d.Window.TranscriptReader = () => path => fails-- > 0 ? throw new InvalidOperationException("busy") : transcript.Read(path);

        t.Controller.RestoreManager();
        t.Timers.FireAll();
        t.Timers.FireAll();

        Assert.Single(lines, l => l.Contains("follows Ended session 5a1e0c2b at C:\\made\\up\\manager.jsonl", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("got nothing (it failed)", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("read 1 items from C:\\made\\up\\manager.jsonl (Ended)", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("manager page: drawn with 0 messages in the chat of Ended session 5a1e0c2b", StringComparison.Ordinal));
    });

    // The same for a read the reader answered with nothing (ClaudeChatReader's answer to an IOException: no items, still
    // at the file's start).
    [Fact]
    public void An_empty_first_read_of_an_ended_manager_is_tried_again() => StaThread.Run(() =>
    {
        var transcript = new FakeTranscript();
        transcript.Add(ClaudeSaid("Yes, it is there.", 5));
        var fails = 1;
        var fake = new ManagerFake();
        using var t = BuildWithManager(fake, () => new ChatSource(ChatSourceKind.Ended, "C:\\made\\up\\manager.jsonl", "5a1e0c2b"), TranscriptPath);
        using var d = DockManager(t);
        d.Window.TranscriptInline = true;
        d.Window.TranscriptTimer = t.Timers.Start;
        d.Window.TranscriptReader = () => path => fails-- > 0 ? new ChatUpdate([], false, 0) : transcript.Read(path);

        t.Controller.RestoreManager();
        Assert.False(DockSays(d, "Yes, it is there."));
        t.Timers.FireAll();

        Assert.True(DockSays(d, "Yes, it is there."));
    });

    // Right after a start the manager's chat may have no answer yet for the first look (the source is None), and a later
    // tick finds it.
    [Fact]
    public void A_manager_panel_restored_before_its_chat_is_known_shows_the_replies_once_it_is() => StaThread.Run(() =>
    {
        var transcript = new FakeTranscript();
        transcript.Add(ClaudeSaid("Yes, it is there.", 5));
        var source = ChatSource.Nothing;
        var fake = new ManagerFake();
        using var t = BuildWithManager(fake, () => source, TranscriptPath);
        using var d = DockManager(t);
        d.Window.TranscriptTimer = t.Timers.Start;
        d.Window.TranscriptReader = () => transcript.Read;

        t.Controller.RestoreManager();
        source = new ChatSource(ChatSourceKind.Live, "C:\\made\\up\\manager.jsonl", "5a1e0c2b");
        t.Timers.FireAll();
        PumpUntil(d.Window, () => DockSays(d, "Yes, it is there."));

        Assert.True(DockSays(d, "Yes, it is there."));
    });
}
