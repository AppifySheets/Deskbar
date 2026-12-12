using System.IO;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Deskbar.Core.Voice;
using Deskbar.Windows.Voice;

namespace Deskbar.App.Voice;

/// <summary>
/// A recording waiting under a box to go with the task or comment (Manage's "Keep recordings with the task" on): its
/// WAV in Deskbar's temp folder until the add or post copies it under the task, and how long it is.
/// </summary>
sealed record PendingRecording(string File, TimeSpan Duration);

// WHAT EVERY VOICE NOTE SHARES. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md.
//
//   Settings   the two Manage settings, read at the moment a note is turned into words (the App wires them to
//              WorkspaceManager.State; the tests and a window built without the App get Detect and keep).
//   Engine     the one WhisperEngine, made on the first note (its factory loads the model only then) and kept.
//   Words      a note's samples to words: detection first when the Language setting asks for it, then Whisper with the
//              route's language (VoiceRoute; PR 2 adds the Gemini engine there).
//   Save       pending recordings copied under the task, task-audio\<task id>\<stamp>.wav (TaskAudio names them), all or
//              nothing, for the same describe callbacks and posts that save pictures (TaskImageFiles.Save's twin).
//   Player     the one MediaPlayer that plays a recording from a chip: starting another stops the one playing.
static class VoiceNotes
{
    /// <summary>Recording red: the box's edge and the dot while listening (the design's mockup, #FF5A5F).</summary>
    public static readonly Brush Red = Frozen(Color.FromRgb(0xFF, 0x5A, 0x5F));

    /// <summary>The Language and Keep recordings settings, read when a note is turned into words.</summary>
    internal static Func<(VoiceLanguage Language, bool Keep)> Settings { get; set; } = () => (VoiceLanguage.Detect, true);

    /// <summary>
    /// The microphone a note records from (AppState.VoiceMicrophone, Deskbar task 7387962b), read when a note starts;
    /// null is the Windows default. The App wires it to WorkspaceManager.State; the tests get the default.
    /// </summary>
    internal static Func<Microphone?> Microphone { get; set; } = () => null;

    /// <summary>
    /// Whether a note also keeps pictures of the screens (AppState.VoiceScreenshots, ScreenWatch), read when a note starts.
    /// Off for the tests and until the App wires it.
    /// </summary>
    internal static Func<bool> Screenshots { get; set; } = () => false;

    /// <summary>Picks the microphone from the microphone's right-click menu (WorkspaceManager.SetVoiceMicrophone in the App).</summary>
    internal static Func<Microphone?, Result> SetMicrophone { get; set; } = _ => Result.Success();

    /// <summary>Where the speech model lives (AppPaths.ModelsDir).</summary>
    internal static string ModelsDir { get; set; } = AppPaths.ModelsDir;

    /// <summary>Where a recording waits before its task or comment is saved. Deskbar's own folder under %TEMP%.</summary>
    internal static string TempDir => Path.Combine(Path.GetTempPath(), "Deskbar-voice");

    static readonly Lazy<WhisperEngine> engine = new(() => new WhisperEngine(SpeechModel.PathIn(ModelsDir)));

    /// <summary>A note's words: detected or pinned language, then Whisper (see the header).</summary>
    internal static async Task<Result<string>> Words(float[] samples, VoiceLanguage language, CancellationToken cancel)
    {
        var detected = VoiceRoute.NeedsDetection(language)
            ? await engine.Value.Detect(samples, cancel)
            : Result.Success(Maybe<string>.None);
        if (detected.IsFailure) return Result.Failure<string>(detected.Error);
        var route = VoiceRoute.For(language, detected.Value);
        ClickTrace.Write($"voice: {samples.Length / (double)Captured.SampleRate:0.0} s note, language {route.Language}"
                         + (VoiceRoute.NeedsDetection(language) ? $" (detected {detected.Value.GetValueOrDefault("nothing")})" : " (pinned)"));
        return await engine.Value.Transcribe(samples, route.Language, cancel);
    }

    /// <summary>
    /// The recording written as a WAV in <see cref="TempDir"/>, to wait under the box. Runs on the pool (the caller's
    /// Task.Run): a five-minute note is about 10 MB.
    /// </summary>
    internal static Result<PendingRecording> Keep(Captured captured)
    {
        var file = Path.Combine(TempDir, $"{Guid.NewGuid():N}.wav");
        return captured.WriteWav(file).Map(() => new PendingRecording(file, captured.Duration));
    }

    /// <summary>
    /// Copies the recordings under the task, named by <paramref name="at"/> and their place in the list, and returns them
    /// as TaskAudio's recordings in order. All or nothing: on a failure the copies already made are deleted again. Copies,
    /// not moves, so a refused post keeps its recordings waiting under the box for the next try; the temp files go once
    /// the post or add went through (Forget).
    /// </summary>
    internal static Result<IReadOnlyList<TaskRecording>> Save(string stateDir, Guid taskId, IReadOnlyList<PendingRecording> recordings, DateTimeOffset at)
    {
        if (recordings.Count == 0) return Result.Success<IReadOnlyList<TaskRecording>>([]);
        var relatives = recordings.Select((_, i) => TaskAudio.RelativeFor(taskId, at, i)).ToArray();
        var paths = relatives.Select(relative => TaskAudio.Resolve(relative, stateDir).Value).ToArray();
        return Result.Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(paths[0])!);
                paths.Zip(recordings).ToList().ForEach(pair => File.Copy(pair.Second.File, pair.First, overwrite: false));
            }, e => $"The recordings could not be saved: {e.Message}")
            .Map(() => (IReadOnlyList<TaskRecording>)relatives.Zip(recordings, (relative, r) => new TaskRecording(relative, r.Duration)).ToArray())
            .TapError(_ => paths.Where(File.Exists).ToList().ForEach(path => Result.Try(() => File.Delete(path))));
    }

    /// <summary>
    /// The markdown with the recordings saved under the task and their lines after it (TaskAudio.Join): what a describe
    /// callback or a post hands on. As given when there are none.
    /// </summary>
    internal static Result<string> Attach(string stateDir, Guid taskId, string markdown, IReadOnlyList<PendingRecording> recordings, DateTimeOffset at) =>
        Save(stateDir, taskId, recordings, at).Map(saved => TaskAudio.Join(markdown, saved));

    /// <summary>
    /// Deletes waiting recordings' temp files (a post went through, or the box was emptied). One playing from its chip is
    /// stopped first: MediaPlayer holds the file open while it plays, and the delete would fail.
    /// </summary>
    internal static void Forget(IEnumerable<PendingRecording> recordings) =>
        recordings.ToList().ForEach(r =>
        {
            Release(r.File);
            Result.Try(() => { if (File.Exists(r.File)) File.Delete(r.File); });
        });

    /// <summary>
    /// Leftovers in <see cref="TempDir"/> older than a day are deleted: a recording waiting under a box when Deskbar was
    /// closed or crashed is never posted, and nothing else would ever remove it. A day, not "everything", so a second
    /// copy of Deskbar started meanwhile (a Debug build beside the installed one) keeps what is waiting under its boxes.
    /// Runs once at start, on the pool.
    /// </summary>
    internal static void SweepTemp() =>
        Result.Try(() =>
        {
            if (!Directory.Exists(TempDir)) return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            Directory.EnumerateFiles(TempDir, "*.wav").Where(file => File.GetLastWriteTimeUtc(file) < cutoff).ToList()
                .ForEach(file => Result.Try(() => File.Delete(file)));
        });

    /// <summary>
    /// Stops the player when it is playing <paramref name="path"/> or anything under it (a task's task-audio folder), so the
    /// file can be deleted: MediaPlayer keeps it open while it plays. Call on the UI thread, before deleting.
    /// </summary>
    internal static void Release(string path)
    {
        if (playing is { } now && (string.Equals(now, path, StringComparison.OrdinalIgnoreCase)
                                   || now.StartsWith(path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            Stop();
    }

    /// <summary>
    /// Stops the player when it plays one of task <paramref name="taskId"/>'s saved recordings, before the task is deleted
    /// and TaskService removes its task-audio folder (which a playing file would keep from going).
    /// </summary>
    internal static void ReleaseTask(Guid taskId)
    {
        var folder = $"{Path.DirectorySeparatorChar}{TaskAudio.Folder}{Path.DirectorySeparatorChar}{taskId}{Path.DirectorySeparatorChar}";
        if (playing?.Contains(folder, StringComparison.OrdinalIgnoreCase) == true) Stop();
    }

    // --- playing a recording ------------------------------------------------------------------------------------------

    static MediaPlayer? player;
    static string? playing;

    /// <summary>The file playing now, if any (a chip shows a stop face for it).</summary>
    internal static string? Playing => playing;

    /// <summary>Plays <paramref name="file"/>, or stops it when it is the one playing. Another one playing stops first.</summary>
    internal static void PlayOrStop(string file)
    {
        var again = playing == file;
        Stop();
        if (again || !File.Exists(file)) return;
        player = new MediaPlayer();
        player.MediaEnded += (_, _) => Stop();
        player.MediaFailed += (_, e) =>
        {
            ClickTrace.Write($"voice: a recording would not play: {e.ErrorException?.Message}");
            Stop();
        };
        player.Open(new Uri(file));
        player.Play();
        playing = file;
    }

    static void Stop()
    {
        player?.Stop();
        player?.Close();
        player = null;
        playing = null;
    }

    static Brush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }
}
