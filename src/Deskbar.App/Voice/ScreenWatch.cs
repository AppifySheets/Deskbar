using System.Drawing;
using System.Drawing.Imaging;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;
using Deskbar.Windows.Voice;

namespace Deskbar.App.Voice;

// THE SCREENS WHILE A NOTE IS SPOKEN (Deskbar task 7387962b; Petre on task a9fee2c1: "it should see my screens, maybe take
// screenshots every second as i'm recording the voice note"). Manage's "Take screenshots while I speak"
// (AppState.VoiceScreenshots, off until turned on) starts one of these beside the recorder; the pictures it keeps wait
// under the box with the words, like pasted ones, so the session sees what was on screen while it was talked about.
//
// ONCE A SECOND, off the UI thread, every screen is grabbed (ScreenGrab: scaled down to about what Claude reads, with a
// fingerprint). A picture a second of every screen would bury a session in images (a minute on two screens is 120 of
// them, and each costs the session a share of its context), so only the screens' SETTLED states are kept:
//
//   Each screen has a current shot. A grab that looks like it (ScreenGrab.Changed false) replaces its picture, so the
//   shot is the latest picture of that state, after a page finished loading or a scroll stopped; the shot keeps the
//   FIRST grab's fingerprint, so a change spread over several seconds (a slow scroll), each second too small to count,
//   still closes it once it adds up. A grab that differs closes the current shot (it is kept) and starts a new one.
//   When the note ends, the current shots are kept too.
//
// At most Most pictures go with a note: when more were kept, each screen's first and last stay and the rest are thinned
// evenly, in time order. The pictures are JPEGs (a screen at this size is a few hundred KB as JPEG, several times that as
// PNG), encoded on the pool as they are taken, so the end of a note only hands over what is already made.
//
// NO WPF OBJECT ON THE POOL. Every WPF image type is a DispatcherObject, and making one on a thread without a dispatcher
// makes that thread a dispatcher, which registers a window class that is never given back; pool threads come and go, so
// a day of notes would fill the atom table (CLAUDE.md's "Not enough memory resources" trap, and FloatingBar.Bookmarks'
// "raw pixels only" rule). So the JPEG is made with GDI+ (System.Drawing), and the thumbnails for the box's row are made
// by the caller on the UI thread from the bytes Finish returns.
//
// A grab that fails (a locked session, a screen unplugged mid-note) is skipped; the note never fails because of its
// screenshots. Dispose stops the timer; Finish stops it and returns the pictures.
sealed class ScreenWatch : IDisposable
{
    /// <summary>The most pictures one note brings (see the header).</summary>
    public const int Most = 10;

    // The kept pictures beyond which older middle ones are dropped while recording, so a five-minute note on a busy screen
    // holds at most this many JPEGs in memory (a few MB) before Finish thins them to Most.
    const int Held = 60;

    readonly object gate = new();
    readonly List<Shot> kept = [];
    readonly Dictionary<int, Shot> current = [];
    readonly IDisposable timer;
    int order;
    bool stopped;

    internal sealed record Shot(int Screen, int Order, byte[] Fingerprint, byte[] Jpeg);

    ScreenWatch(IScheduler scheduler) =>
        timer = Observable.Timer(TimeSpan.Zero, TimeSpan.FromSeconds(1), scheduler).Subscribe(_ => Take());

    /// <summary>Starts watching now: a first grab at once, then one a second, on the pool.</summary>
    public static ScreenWatch Start() => new(TaskPoolScheduler.Default);

    /// <summary>
    /// Stops watching and returns the JPEGs to go with the note, in time order, at most <see cref="Most"/>. Any thread;
    /// turn them into the box's pictures with <see cref="Pictures"/> on the UI thread.
    /// </summary>
    public IReadOnlyList<byte[]> Finish()
    {
        Dispose();
        lock (gate) return Thinned(kept.Concat(current.Values).OrderBy(s => s.Order).ToList(), Most).Select(s => s.Jpeg).ToList();
    }

    /// <summary>The JPEGs as pictures waiting under a box, thumbnails made here: call on the UI thread (see the header).</summary>
    public static IReadOnlyList<TaskImageFiles.Pending> Pictures(IReadOnlyList<byte[]> jpegs) =>
        jpegs.Select(jpeg => Result.Try(() => new TaskImageFiles.Pending(jpeg, true, ReportImages.Thumbnail(jpeg))))
            .Where(r => r.IsSuccess)
            .Select(r => r.Value)
            .ToList();

    public void Dispose()
    {
        lock (gate) stopped = true;
        timer.Dispose();
    }

    // One tick, on the pool (Observable.Timer never overlaps its own ticks for one subscription).
    void Take()
    {
        lock (gate)
            if (stopped) return;
        // A screen that is off or asleep grabs as pure black (measured with the PC locked: one screen all zeros), which is
        // no picture of anything.
        ScreenGrab.All().Where(frame => frame.Fingerprint.Any(cell => cell > 2)).ToList().ForEach(frame =>
        {
            var jpeg = Result.Try(() => Jpeg(frame)).TapError(e => ClickTrace.Write($"voice: a screenshot could not be encoded: {e}"));
            if (jpeg.IsFailure) return;
            lock (gate)
            {
                if (stopped) return;
                var shot = new Shot(frame.Screen, order++, frame.Fingerprint, jpeg.Value);
                if (current.TryGetValue(frame.Screen, out var last) && ScreenGrab.Changed(last.Fingerprint, frame.Fingerprint)) kept.Add(last);
                // Settled or new, this grab is the screen's current shot; a settled one keeps its place in time.
                current[frame.Screen] = last is not null && !ScreenGrab.Changed(last.Fingerprint, frame.Fingerprint)
                    ? shot with { Order = last.Order, Fingerprint = last.Fingerprint }
                    : shot;
                if (kept.Count > Held)
                {
                    var thinned = Thinned(kept, Held / 2);
                    kept.Clear();
                    kept.AddRange(thinned);
                }
            }
        });
    }

    // At most `most` shots, in time order: each screen's first and last are kept, then the rest evenly spaced.
    internal static IReadOnlyList<Shot> Thinned(IReadOnlyList<Shot> shots, int most)
    {
        if (shots.Count <= most) return shots;
        var anchors = shots.GroupBy(s => s.Screen).SelectMany(g => new[] { g.First(), g.Last() }).Distinct().ToHashSet();
        var others = shots.Where(s => !anchors.Contains(s)).ToList();
        var room = Math.Max(0, most - anchors.Count);
        var picked = room == 0 ? [] : Enumerable.Range(0, room).Select(i => others[(int)((i + 0.5) * others.Count / room)]);
        return anchors.OrderBy(s => s.Order).Take(most).Concat(picked).Distinct().OrderBy(s => s.Order).ToList();
    }

    static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    // The frame's BGRA rows as a JPEG at quality 85 (screen text stays readable at that quality), through GDI+ over the
    // pinned pixels, so no WPF object is made here (see the header).
    static byte[] Jpeg(ScreenFrame frame)
    {
        var pinned = GCHandle.Alloc(frame.Bgra, GCHandleType.Pinned);
        try
        {
            using var bitmap = new Bitmap(frame.Width, frame.Height, frame.Width * 4, PixelFormat.Format32bppRgb, pinned.AddrOfPinnedObject());
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            using var stream = new System.IO.MemoryStream();
            bitmap.Save(stream, JpegCodec, quality);
            return stream.ToArray();
        }
        finally
        {
            pinned.Free();
        }
    }
}
