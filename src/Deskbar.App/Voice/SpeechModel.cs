using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using CSharpFunctionalExtensions;

namespace Deskbar.App.Voice;

// THE SPEECH MODEL voice notes need, fetched once per machine. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md,
// "Pieces" (SpeechModel) and "What the user sees" (the first press downloads it after a one-line confirmation).
//
// Whisper's small model quantised to q5_1, from the whisper.cpp repository on Hugging Face, saved as
// %LOCALAPPDATA%\Deskbar\models\ggml-small-q5_1.bin (AppPaths.ModelsDir says why local and why DESKBAR_APPDATA leaves it).
// About 190 MB, so nothing fetches it until someone presses a microphone and says yes.
//
// THE DOWNLOAD goes to a ".part" file beside the model, reports its progress about ten times a second (the update
// download's CopyWithProgress, reused), and is checked against the SHA-256 below before it is renamed into place. A
// download cut off, or one that does not hash right (a proxy's error page, a model replaced upstream), is deleted and
// fails with words the box can show; nothing half-written is ever loaded. The hash and size were taken from the copy the
// design's measurements used (2026-12-12). If the file upstream changes, every machine refuses it until this changes too,
// which is the point: the model is native code's input, and only the measured one is trusted.
//
// ITS OWN HttpClient. The update service's has a 10 s timeout, which a 190 MB download over a slow line would hit
// every time; this one has no overall timeout. Instead the download is cancelled when NOTHING ARRIVES FOR A MINUTE
// (IdleLimit): a stalled connection would otherwise hang forever, and since every press joins the running download, the
// microphone would be stuck on "Downloading" until a restart. Cancelled, the .part file is deleted and the next press
// starts afresh.
//
// ONE DOWNLOAD AT A TIME, SHARED. Four boxes have a microphone, and two of them pressed on a fresh machine must not start
// two downloads writing one .part file. The first press starts it; any press while it runs gets the same task.
static class SpeechModel
{
    /// <summary>The model's file name in the models folder.</summary>
    public const string FileName = "ggml-small-q5_1.bin";

    /// <summary>Where it comes from.</summary>
    public static readonly Uri Source = new("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin");

    /// <summary>Its SHA-256, lower-case hex (see the header).</summary>
    public const string Sha256 = "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb";

    /// <summary>Its size in bytes, checked before the hash so a wrong file is refused without reading it.</summary>
    public const long Size = 190_085_487;

    /// <summary>The size in the words of the confirmation line.</summary>
    public const string SizeText = "190 MB";

    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    // How long the download may go without a byte before it is given up (see ITS OWN HttpClient).
    static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);
    static readonly object Gate = new();
    static Task<Result>? running;

    /// <summary>The model's full path in <paramref name="modelsDir"/>.</summary>
    public static string PathIn(string modelsDir) => Path.Combine(modelsDir, FileName);

    /// <summary>
    /// Whether the model is there to use: a file of the right size. The hash is checked once, when it is downloaded; a
    /// file that is there at the right size was put there by that check (or by hand, by someone who meant it).
    /// </summary>
    public static bool IsPresent(string modelsDir) =>
        Result.Try(() => new FileInfo(PathIn(modelsDir)) is { Exists: true, Length: Size }).GetValueOrDefault(false);

    /// <summary>Whether a download is under way (a box pressed meanwhile shows its progress instead of asking again).</summary>
    public static bool Downloading
    {
        get
        {
            lock (Gate) return running is { IsCompleted: false };
        }
    }

    /// <summary>
    /// Downloads the model into <paramref name="modelsDir"/>, or joins the download already running. <paramref name="progress"/>
    /// gets 0..1 on whichever thread the copy runs on.
    /// </summary>
    public static Task<Result> Download(string modelsDir, Action<double> progress)
    {
        lock (Gate)
        {
            if (running is { IsCompleted: false } joined)
            {
                listeners += progress;
                return joined;
            }
            listeners = progress;
            running = Task.Run(() => Fetch(modelsDir));
            return running;
        }
    }

    // Everyone waiting on the one download hears its progress.
    static Action<double>? listeners;

    static async Task<Result> Fetch(string modelsDir)
    {
        var target = PathIn(modelsDir);
        var partial = target + ".part";
        // Armed for the first minute (the request and its headers) and pushed back a minute by every progress report.
        using var idle = new CancellationTokenSource(IdleLimit);
        try
        {
            Directory.CreateDirectory(modelsDir);
            using (var response = await Http.GetAsync(Source, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                await using var file = File.Create(partial);
                await UpdateService.CopyWithProgress(source, file, response.Content.Headers.ContentLength ?? Size,
                    (copied, total) =>
                    {
                        idle.CancelAfter(IdleLimit);
                        Report(total > 0 ? (double)copied / total : 0);
                    }, idle.Token).ConfigureAwait(false);
            }
            var checkedFile = Check(partial);
            if (checkedFile.IsFailure)
            {
                Delete(partial);
                return checkedFile;
            }
            File.Move(partial, target, overwrite: true);
            return Result.Success();
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested)
        {
            Delete(partial);
            return Result.Failure("The speech model download stalled (nothing arrived for a minute). Press the microphone to try again.");
        }
        // Everything else too: this runs unobserved on the pool behind an async void press, so nothing may escape it.
        catch (Exception e)
        {
            Delete(partial);
            return Result.Failure($"The speech model could not be downloaded: {e.Message}");
        }
    }

    static void Report(double fraction)
    {
        Action<double>? hear;
        lock (Gate) hear = listeners;
        hear?.Invoke(Math.Clamp(fraction, 0, 1));
    }

    // The size first (cheap), then the hash (a second or two over 190 MB, on the pool).
    static Result Check(string path)
    {
        if (new FileInfo(path).Length != Size) return Result.Failure("The speech model downloaded was not the expected file (its size is wrong).");
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return hash == Sha256 ? Result.Success() : Result.Failure("The speech model downloaded was not the expected file (its checksum is wrong).");
    }

    static void Delete(string path) => Result.Try(() => { if (File.Exists(path)) File.Delete(path); });
}
