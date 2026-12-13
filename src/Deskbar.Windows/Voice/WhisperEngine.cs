using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Deskbar.Windows.Voice;

// WHISPER ON THIS PC, the engine that turns a voice note into words. Design:
// docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the words come from" and "Pieces".
//
// Whisper.net 1.9.1 with Whisper.net.Runtime (the CPU build of whisper.cpp), the small model quantised to q5_1
// (SpeechModel downloads it). Measured on the owner's i9-14900K: an 8 s note in about 1.7 s on 16 threads, where all 32
// threads took about 3 s, so the thread count is half the logical processors, at most 16 (Threads).
//
// ONE FACTORY FOR THE APP'S LIFE. Loading the model costs a few hundred milliseconds and about 250 MB, so the factory is
// made on the first note, never at start (a machine that never records never pays for it), and kept. A processor is
// cheap and made per note; notes are transcribed one at a time (the gate), since two at once would only halve each
// other's speed on the same cores.
//
// EVERYTHING HERE IS SLOW, so every public call runs on the thread pool and returns a Task: the boxes await it and stay
// usable meanwhile ("Writing it down" in the design).
//
// THE NATIVE DLLS IN THE SINGLE-FILE EXE. Whisper.net.Runtime ships whisper.dll and three ggml DLLs as content items with
// the relative path runtimes\win-x64\ (its build\Whisper.net.Runtime.targets), and Whisper.net's loader looks for a
// "runtimes" folder in, in order: RuntimeOptions.LibraryPath's directory, the AppDomain's relative search path, its base
// directory, the assembly's directory and the exe's directory (NativeLibraryLoader.GetRuntimePaths, read in its source).
// The release is published single-file with IncludeNativeLibrariesForSelfExtract (release.yml), and the bundler puts
// native DLLs inside the exe and extracts them at first start to the bundle's extraction folder
// (%TEMP%\.net\Deskbar\<hash>\ unless DOTNET_BUNDLE_EXTRACT_BASE_DIR says otherwise), keeping their relative paths. None
// of the loader's own places is that folder: the base directory of a single-file app is the exe's folder, and a bundled
// assembly has no location. So before the first factory, PointAtNativeLibraries finds the folder that really holds
// runtimes\win-x64\whisper.dll, looking first beside the exe (a Debug build, `dotnet run`, the Store package's loose
// files) and then in each folder the host lists in NATIVE_DLL_SEARCH_DIRECTORIES (where a single-file host names its
// extraction folder), and hands it to RuntimeOptions.LibraryPath. The loader takes the DIRECTORY of LibraryPath and adds
// "runtimes" to it, so LibraryPath is set to a path inside the folder, not to the folder itself. NOT YET MEASURED on a
// published exe: the manual test script's VN1 checks it, and a miss shows in the box as Whisper.net's own "Native
// Library not found" message rather than as a crash.
//
// Only the CPU runtime is shipped, so the runtime order is the CPU build alone (then its no-AVX twin, which a later
// package could add): the loader then never probes for CUDA or Vulkan, which would only cost time.
public sealed class WhisperEngine : IDisposable
{
    readonly string modelPath;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly object building = new();
    WhisperFactory? factory;

    /// <param name="modelPath">The ggml model file (SpeechModel's path).</param>
    public WhisperEngine(string modelPath) => this.modelPath = modelPath;

    /// <summary>Half the logical processors, at least 1 and at most 16 (measured, see the header).</summary>
    public static int Threads => Math.Clamp(Environment.ProcessorCount / 2, 1, 16);

    /// <summary>
    /// Which of the two candidate languages (VoiceRoute.Candidates) the note is in, by Whisper's own detection
    /// restricted to them. None when detection gave no answer; the route then reads English.
    /// </summary>
    public Task<Result<Maybe<string>>> Detect(float[] samples, CancellationToken cancel) =>
        Gated(cancel, () =>
        {
            using var processor = Factory().CreateBuilder().WithThreads(Threads).WithLanguage("auto").Build();
            var detected = processor.DetectLanguageWithProbability(samples.AsSpan(), VoiceRoute.Candidates.ToArray().AsSpan());
            return Task.FromResult(Maybe.From(detected.language));
        });

    /// <summary>The note's words in <paramref name="language"/> (Whisper's code), cleaned of its silence markers.</summary>
    public Task<Result<string>> Transcribe(float[] samples, string language, CancellationToken cancel) =>
        Gated(cancel, async () =>
        {
            using var processor = Factory().CreateBuilder().WithThreads(Threads).WithLanguage(language).Build();
            var segments = new List<string>();
            await foreach (var segment in processor.ProcessAsync(samples, cancel).ConfigureAwait(false))
                segments.Add(segment.Text);
            return VoiceText.Clean(segments);
        });

    public void Dispose()
    {
        lock (building) if (factory is { } made) Result.Try(made.Dispose);
        gate.Dispose();
    }

    // The factory, made on the first note and kept (ONE FACTORY FOR THE APP'S LIFE). Not a Lazy: a Lazy in
    // ExecutionAndPublication mode caches the exception of a failed first load, so one bad start (the model file still
    // being moved into place, a native library the antivirus held a moment) would break voice notes until a restart. Here a
    // failure leaves the field empty and the next note tries again.
    WhisperFactory Factory()
    {
        lock (building)
        {
            if (factory is not null) return factory;
            PointAtNativeLibraries();
            return factory = WhisperFactory.FromPath(modelPath);
        }
    }

    // One note at a time, on the pool, with any exception (the model missing or corrupt, the native library not found)
    // turned into a failure the box can show.
    async Task<Result<T>> Gated<T>(CancellationToken cancel, Func<Task<T>> work)
    {
        try
        {
            await gate.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Result.Failure<T>("Cancelled.");
        }
        // Work cancelled while it waited at the gate is dropped before it starts (Deskbar task b735ed8c): a live-words
        // pass cancelled by the note's stop must not run a whole encoder pass in front of the note's own final pass.
        // A detection that has started cannot be stopped (whisper.cpp's call is synchronous), so this is the one place.
        if (cancel.IsCancellationRequested)
        {
            gate.Release();
            return Result.Failure<T>("Cancelled.");
        }
        try
        {
            return Result.Success(await Task.Run(work, cancel).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            return Result.Failure<T>("Cancelled.");
        }
        catch (Exception e)
        {
            return Result.Failure<T>($"The words could not be made: {e.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    // See THE NATIVE DLLS IN THE SINGLE-FILE EXE in the header. Runs before each attempt to make the factory (so at most
    // once after a success), before any WhisperFactory exists (RuntimeOptions is read only then).
    static void PointAtNativeLibraries()
    {
        RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
        var searched = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var holder = new[] { AppContext.BaseDirectory }.Concat(searched)
            .FirstOrDefault(folder => File.Exists(Path.Combine(folder, "runtimes", "win-x64", "whisper.dll")));
        // A path INSIDE the folder: the loader uses its directory (see the header). Left alone when nothing was found,
        // so the loader's own search runs and its own message says what is missing.
        if (holder is not null) RuntimeOptions.LibraryPath = Path.Combine(holder, "runtimes");
    }
}
