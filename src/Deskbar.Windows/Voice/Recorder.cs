using System.Buffers.Binary;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Deskbar.Windows.Voice;

/// <summary>
/// Why the microphone could not be used: the words for the box, and whether the cause is Windows' "Let desktop apps
/// access your microphone" switch, in which case the box offers the privacy page.
/// </summary>
public sealed record MicrophoneProblem(string Text, bool PrivacySwitch);

/// <summary>
/// A finished recording: 16 kHz mono, as float samples in -1..1 for Whisper and as the 16-bit PCM it was captured in,
/// for the WAV a kept recording is saved as.
/// </summary>
public sealed record Captured(float[] Samples, byte[] Pcm16)
{
    /// <summary>Whisper's rate, and the rate the recorder asks Windows for.</summary>
    public const int SampleRate = 16000;

    /// <summary>How long the recording is.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(Samples.Length / (double)SampleRate);

    /// <summary>
    /// The loudest sample, 0..1. Below <see cref="Silence"/> the microphone sent nothing at all (Deskbar task 7387962b:
    /// a USB capture interface that was Windows' default delivered a peak of 1 in 32768 for three seconds, while a live
    /// microphone's room noise alone peaked near 1%).
    /// </summary>
    public float Peak => peak ??= Samples.Length == 0 ? 0f : Samples.Max(Math.Abs);

    float? peak;

    /// <summary>A peak below this is a dead input rather than a quiet room (about -50 dBFS; see <see cref="Peak"/>).</summary>
    public const float Silence = 0.001f;

    /// <summary>The 16-bit samples as floats, the way whisper.cpp wants them.</summary>
    public static Captured From(byte[] pcm16)
    {
        var shorts = MemoryMarshal.Cast<byte, short>(pcm16.AsSpan(0, pcm16.Length & ~1));
        var samples = new float[shorts.Length];
        for (var i = 0; i < shorts.Length; i++) samples[i] = shorts[i] / 32768f;
        return new Captured(samples, pcm16);
    }

    /// <summary>
    /// The recording as a canonical 44-byte-header WAV (PCM, 16 kHz, mono, 16-bit), which MediaPlayer, Explorer and any
    /// player opens. Written whole, so a crash mid-write leaves a short file rather than a header that lies.
    /// </summary>
    public Result WriteWav(string path) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var writer = new WaveFileWriter(path, new WaveFormat(SampleRate, 16, 1));
            writer.Write(Pcm16, 0, Pcm16.Length);
        }, e => $"The recording could not be saved: {e.Message}");
}

// THE MICROPHONE FOR A VOICE NOTE. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Pieces".
//
// NAudio's WasapiRecorder (NAudio 3; WasapiCapture is [Obsolete] there in its favour) captures in shared mode from the
// microphone Settings names (AppState.VoiceMicrophone, Deskbar task 7387962b), or from the Windows default capture device
// when none is named. A named microphone that is unplugged or disabled is NOT swapped for the default: on a PC with two
// inputs the default is the one that was recording silence, so the box says the picked one is missing instead. It is asked for 16 kHz, mono, 16-bit PCM, and in shared mode NAudio always initialises
// the client with AUTOCONVERTPCM | SRC_DEFAULT_QUALITY (read in its source, WasapiRecorder.InitializeStandard), so
// Windows' own audio engine resamples and mixes down to that. What arrives is therefore exactly what a kept WAV holds
// and, divided by 32768, what Whisper reads: no resampler of our own, and five minutes is under 10 MB of memory.
//
// START IS SLOW AND CAN FAIL, so it never runs on the UI thread: Start builds the recorder and starts it on the thread
// pool. Building activates the device (no microphone fails here with E_NOTFOUND), and starting initialises the audio
// client (Windows' "Let desktop apps access your microphone" switch, when off, fails here with E_ACCESSDENIED). Each
// failure is turned into a MicrophoneProblem the box can show.
//
// THE CAPTURE THREAD is NAudio's. DataAvailable runs on it: the bytes are appended, the peak of the packet is pushed to
// Levels for the box's meter, and at Longest the recorder stops itself. RecordingStopped (raised on that thread, since
// the recorder is built on the pool where there is no synchronisation context to post to) settles Finished: the
// recording, or the error that ended it, or a failure saying it was discarded. Disposal happens off that thread,
// because disposing joins the capture thread and must not be done from inside it.
public sealed class Recorder : IDisposable
{
    /// <summary>A note stops by itself at five minutes (the design's cap: a long dictation is a document, not a note).</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(5);

    // Bytes of 16-bit mono at 16 kHz per second, and the cap in bytes.
    const int BytesPerSecond = Captured.SampleRate * 2;
    static readonly long MaxBytes = (long)(Longest.TotalSeconds * BytesPerSecond);

    // Windows' error codes for the two failures the box explains in words of its own.
    const int AccessDenied = unchecked((int)0x80070005);
    const int NotFound = unchecked((int)0x80070490);
    const int DeviceInvalidated = unchecked((int)0x88890004);

    readonly WasapiRecorder recorder;
    readonly MMDevice device;
    readonly MemoryStream pcm = new();
    readonly Subject<float> levels = new();
    readonly TaskCompletionSource<Result<Captured, MicrophoneProblem>> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile bool discarded;
    int disposed;

    Recorder(MMDevice device)
    {
        this.device = device;
        DeviceName = Microphones.NameOf(device);
        recorder = new WasapiRecorderBuilder()
            .WithDevice(device)
            .WithFormat(new WaveFormat(Captured.SampleRate, 16, 1))
            .Build();
        recorder.DataAvailable += (buffer, flags, _, _) => Take(buffer, flags.HasFlag(AudioClientBufferFlags.Silent));
        recorder.RecordingStopped += (_, e) => Settle(e.Exception);
    }

    /// <summary>
    /// The microphone's level while recording, 0 (silence) to 1 (full scale), one value per captured packet (about ten
    /// a second). Raised on the capture thread; the box observes it on its own dispatcher. Completes when recording ends.
    /// </summary>
    public IObservable<float> Levels => levels.AsObservable();

    /// <summary>
    /// The recording once it has stopped, or why there is none (an error, or <see cref="Discard"/>). A problem, not a bare
    /// string, because Windows can refuse the microphone after the start succeeded (the privacy switch turned off while
    /// recording, or a driver that reports E_ACCESSDENIED only on its first packet): RecordingStopped then carries the
    /// access-denied error, and the box still owes the user the privacy line with "Open settings".
    /// </summary>
    public Task<Result<Captured, MicrophoneProblem>> Finished => finished.Task;

    /// <summary>The microphone this note records from, as Windows' sound settings name it.</summary>
    public string DeviceName { get; }

    /// <summary>How much has been recorded so far.</summary>
    public TimeSpan Elapsed
    {
        get
        {
            lock (pcm) return TimeSpan.FromSeconds(pcm.Length / (double)BytesPerSecond);
        }
    }

    /// <summary>
    /// The last <paramref name="tail"/> of what has been recorded so far, while recording goes on: the live words under
    /// the box (Deskbar task b735ed8c, VoicePreview) are made from it. The samples as floats in -1..1, made straight from
    /// the recording under its lock (no byte copy: a pass every two seconds over five minutes would otherwise churn a few
    /// hundred MB through the large object heap), so the capture thread carries on writing as soon as they are read.
    /// </summary>
    public float[] SoFar(TimeSpan tail)
    {
        lock (pcm)
        {
            // Whole 16-bit samples only: the start of the tail is kept even, as every packet is.
            var count = (int)Math.Min(pcm.Length, (long)(tail.TotalSeconds * BytesPerSecond)) & ~1;
            var shorts = MemoryMarshal.Cast<byte, short>(pcm.GetBuffer().AsSpan((int)(pcm.Length - count), count));
            var samples = new float[shorts.Length];
            for (var i = 0; i < shorts.Length; i++) samples[i] = shorts[i] / 32768f;
            return samples;
        }
    }

    /// <summary>
    /// Opens the microphone with endpoint id <paramref name="deviceId"/>, or the Windows default when null, and starts
    /// recording, off the calling thread (see the header). <paramref name="deviceName"/> is the picked one's remembered
    /// name, for the line when it is not there.
    /// </summary>
    public static Task<Result<Recorder, MicrophoneProblem>> Start(string? deviceId = null, string? deviceName = null) =>
        Task.Run(() =>
        {
            Recorder? started = null;
            try
            {
                var opened = Microphones.Open(deviceId);
                if (opened.HasNoValue)
                    return Result.Failure<Recorder, MicrophoneProblem>(new MicrophoneProblem(
                        $"The microphone {deviceName ?? "picked in Settings"} is not connected. Plug it in, or pick another one: right-click the microphone.",
                        PrivacySwitch: false));
                // The device is the recorder's to dispose once built; a build that throws leaves it to us.
                try
                {
                    started = new Recorder(opened.Value);
                }
                catch
                {
                    opened.Value.Dispose();
                    throw;
                }
                started.recorder.StartRecording();
                return Result.Success<Recorder, MicrophoneProblem>(started);
            }
            catch (Exception e)
            {
                started?.Dispose();
                return Result.Failure<Recorder, MicrophoneProblem>(Explain(e));
            }
        });

    /// <summary>Stops recording and keeps what was said: <see cref="Finished"/> then holds the recording.</summary>
    public void Stop() => Result.Try(() => recorder.StopRecording());

    /// <summary>Stops recording and throws it away: <see cref="Finished"/> then fails.</summary>
    public void Discard()
    {
        discarded = true;
        Stop();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        Result.Try(() => recorder.Dispose());
        Result.Try(() => device.Dispose());
        levels.Dispose();
    }

    // One packet from the capture thread. A packet flagged silent carries no meaningful bytes (WASAPI's
    // AUDCLNT_BUFFERFLAGS_SILENT says to treat it as silence), so zeros are written in its place.
    void Take(ReadOnlySpan<byte> buffer, bool silent)
    {
        long length;
        lock (pcm)
        {
            var room = (int)Math.Max(0, Math.Min(buffer.Length, MaxBytes - pcm.Length));
            if (silent) pcm.Write(new byte[room]);
            else pcm.Write(buffer[..room]);
            length = pcm.Length;
        }
        if (!discarded) levels.OnNext(silent ? 0f : Peak(buffer));
        if (length >= MaxBytes) Stop();
    }

    // The loudest sample in the packet, 0..1. A peak rather than RMS: the meter is there to say "it hears you", and a
    // peak moves visibly with speech where RMS of a quiet voice barely lifts off the floor.
    static float Peak(ReadOnlySpan<byte> buffer)
    {
        var peak = 0;
        for (var i = 0; i + 1 < buffer.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(buffer[i..])));
        return Math.Min(1f, peak / 32768f);
    }

    // RecordingStopped: settles Finished, then disposes off the capture thread (see the header).
    void Settle(Exception? error)
    {
        byte[] bytes;
        lock (pcm) bytes = pcm.ToArray();
        finished.TrySetResult(
            discarded ? Result.Failure<Captured, MicrophoneProblem>(new MicrophoneProblem("The recording was thrown away.", PrivacySwitch: false))
            : error is not null ? Result.Failure<Captured, MicrophoneProblem>(Explain(error))
            : Result.Success<Captured, MicrophoneProblem>(Captured.From(bytes)));
        Result.Try(() => levels.OnCompleted());
        _ = Task.Run(Dispose);
    }

    // Windows' failures in the words the box shows. The privacy switch and a missing microphone are named; anything else
    // says what Windows said, which is the most useful thing there is to say about it.
    // The error and every exception it wraps are looked at, since NAudio may hand the COM failure on inside another one
    // (from StartRecording or, later, through RecordingStopped).
    static MicrophoneProblem Explain(Exception e) =>
        Causes(e).Any(x => x is UnauthorizedAccessException || x.HResult == AccessDenied)
            ? new MicrophoneProblem("Windows is not letting Deskbar use the microphone. Turn on \"Let desktop apps access your microphone\".", PrivacySwitch: true)
            : Causes(e).Any(x => x.HResult is NotFound or DeviceInvalidated)
                ? new MicrophoneProblem("No microphone was found. Plug one in or pick a default one in Windows' sound settings.", PrivacySwitch: false)
                : new MicrophoneProblem($"The microphone stopped: {e.Message}", PrivacySwitch: false);

    static IEnumerable<Exception> Causes(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException) yield return x;
    }
}
