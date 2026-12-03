using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// ClipboardWait (Deskbar-reports #21: paste and copy failed now and then over remote desktop, where rdpclip holds the
// clipboard open while it carries a copy across). A paste or copy that finds the clipboard held waits for it on a
// timer, without blocking the window, and runs once it is free, or says who kept it once it gives up. The probe is the
// test's, so the user's real clipboard is never opened or held here; the timer needs a dispatcher, so each test runs on
// its own STA thread and pumps it.
public class ClipboardWaitTests
{
    // Pumps this thread's dispatcher until `done` says so, or the limit passes (then the test's asserts fail on what is
    // missing rather than hang).
    static void PumpUntil(Func<bool> done, TimeSpan limit)
    {
        var frame = new DispatcherFrame();
        var started = DateTime.UtcNow;
        var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        check.Tick += (_, _) =>
        {
            if (!done() && DateTime.UtcNow - started < limit) return;
            check.Stop();
            frame.Continue = false;
        };
        check.Start();
        Dispatcher.PushFrame(frame);
    }

    // A probe that answers "held by rdpclip" `held` times, then "free" for good.
    static Func<Maybe<string>> HeldFor(int held)
    {
        var asked = 0;
        return () => asked++ < held ? Maybe.From("rdpclip") : Maybe<string>.None;
    }

    [Fact]
    public void A_free_clipboard_runs_at_once() => StaThread.Run(() =>
    {
        var ran = 0;
        var gaveUp = new List<string>();

        var now = ClipboardWait.WhenFree("paste", () => ran++, gaveUp.Add, HeldFor(0));

        Assert.True(now);
        Assert.Equal(1, ran);
        Assert.Empty(gaveUp);
    });

    [Fact]
    public void A_held_clipboard_waits_and_runs_once_it_is_free() => StaThread.Run(() =>
    {
        var ran = 0;
        var gaveUp = new List<string>();

        var now = ClipboardWait.WhenFree("paste", () => ran++, gaveUp.Add, HeldFor(3), TimeSpan.FromSeconds(5));

        // Nothing ran yet: the caller went on (the window is not blocked) and the timer does the rest.
        Assert.False(now);
        Assert.Equal(0, ran);
        PumpUntil(() => ran > 0, TimeSpan.FromSeconds(5));
        Assert.Equal(1, ran);
        Assert.Empty(gaveUp);
        Assert.Contains("went ahead", ClipboardWait.Last);
    });

    [Fact]
    public void A_clipboard_held_past_the_patience_gives_up_naming_the_holder() => StaThread.Run(() =>
    {
        var ran = 0;
        var gaveUp = new List<string>();

        ClipboardWait.WhenFree("copy", () => ran++, gaveUp.Add, () => Maybe.From("rdpclip"), TimeSpan.FromMilliseconds(300));
        PumpUntil(() => gaveUp.Count > 0, TimeSpan.FromSeconds(5));

        Assert.Equal(0, ran);
        Assert.Equal(["rdpclip"], gaveUp);
        Assert.Contains("gave up", ClipboardWait.Last);
        Assert.Equal("Not pasted: the clipboard is busy (rdpclip has it open)", ClipboardWait.NotPastedNote("rdpclip"));
    });
}
