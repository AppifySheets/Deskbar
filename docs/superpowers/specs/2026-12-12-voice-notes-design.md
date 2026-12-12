# Voice notes: speak into a task box, get text

[Deskbar task c9eaf195](https://deskbar.app/task#c9eaf195-0762-44c3-9546-0871c41f3fa2).
Mockups and research: [the canvas](https://claude.ai/artifact/JMLtwy9fvPC7ETUrvUTgPT).

## What the owner asked for

"add audio to deskbar, which will be transcribed as text for the task". After the research he picked
Whisper on this PC, then: "we're already using gemini for geo message transcription, maybe use gemini
for georgian", "let's use gemini's subscription, not api", "antigravity or whatever".

## What the user sees

A microphone button sits beside four text boxes: the bar's add box, the tasks panel's add box, the
subtask box and the comment box (the manager's box too, since it is the same builder). Pressing it,
or Ctrl+M while the box has the keyboard:

1. Listening: the box gets a red edge, a pulsing dot, a clock and a live level meter. Enter or the
   mic again stops; Esc throws the recording away. A recording stops by itself at 5 minutes.
2. Writing it down: a spinner line in the box while the words are made. The box stays usable.
3. The words are inserted at the caret, as plain editable text. Nothing is posted or added by
   itself: Enter does what it always does in that box.

The recording waits under the box as a chip (play, duration, x), the way a pasted picture does, and
is saved with the task or comment when it is added. A play chip under the comment in the thread
plays it back.

The first press on a machine without the speech model downloads it (190 MB) with a progress line in
the box, after a one-line confirmation.

## Where the words come from

Measured on the owner's i9-14900K (12-12, Whisper.net 1.9.1, CPU runtime, TTS clips):

| Path | 8 s note | Notes |
|---|---|---|
| Whisper small-q5_1, 16 threads | ~1.7 s | 190 MB model, cased and punctuated |
| Whisper small-q5_1, default 32 threads | ~3 s | the hybrid CPU is slower on all threads |
| Whisper large-v3-turbo-q5_0, 16 threads | ~7 s | 574 MB, 1 GB RAM, sometimes no punctuation |
| Language detection pass | +~1.7 s | doubles the small model's time |
| Gemini CLI, `-m flash-lite` | ~7 s | 3.3 s at Google, the rest is the CLI starting |
| Gemini CLI, default model (3.1 Pro) | ~19 s | thinks first |

Decisions that follow:

- **Whisper small-q5_1 is the model.** Turbo is four times slower for a marginal gain on English.
  No model picker in the first cut.
- **Threads: half the logical processors, at most 16.** 32 threads was slower than 16 on this CPU.
- **Georgian goes to Gemini** through the Gemini CLI, which the owner has installed and signed in
  with his Google account (`selectedAuthType: oauth-personal` in `~/.gemini/settings.json`). This
  runs his subscription's quota, not an API key, and Deskbar only runs Google's own CLI: it never
  reads the CLI's tokens. Antigravity is not used: it is an IDE with no scriptable headless mode,
  and draws on the same subscription.
- **Language detection decides the route.** `DetectLanguageWithProbability(samples, "en", "ka")`
  (restricted to the two candidates) runs first. English is then transcribed by Whisper with the
  language pinned; Georgian goes to Gemini and Whisper's decoding is skipped. The setting can pin
  the language instead, which saves the detection pass. Detection only chooses between `en` and
  `ka`, so speech in any other language comes out labelled one of the two, and one labelled `ka`
  goes to Gemini under the default setting. That is accepted: the owner speaks these two, and Gemini
  writes down whatever language it hears. Georgian notes only stays the default (the owner's pick);
  Manage's line beside the setting says that those recordings go to Google.
- **The Claude API cannot hear.** It takes text and pictures, so a comment reaches the session as
  its words; the audio line is stripped before the briefing (below).

The Gemini call, as measured:

```
GEMINI_CLI_TRUST_WORKSPACE=true NO_BROWSER=true gemini -m flash-lite -e none --approval-mode plan -o json \
  -p "Transcribe the speech in @note.wav verbatim, in the language it is spoken in. Reply with the transcript only, no comments."
```

(The prompt names no language: with "Georgian in Georgian script" in it, flash-lite answered an
English note with reasoning about the conflict before the transcript. `NO_BROWSER` makes an expired
sign-in fail fast instead of opening a browser and waiting; not measured.)

run in a fresh temp folder holding only the WAV; the JSON's `response` field is the text. `-e none`
skips extensions, `--approval-mode plan` keeps it read-only, and the trust variable is the
documented headless switch. If `gemini` is not on the PATH, or it fails, or times out (30 s plus
half the note's length, so a five-minute note gets three minutes), or answers with more words than
speech of that length could hold (6 a second plus 20: a comment or an answer instead of the
transcript), a Georgian note falls back to Whisper with the language pinned to `ka` and the box
says why. A missing CLI is said once per run, since Manage says it too. A code fence or quotes
around the reply are taken off.

## Settings (Manage, Settings, a "Voice notes" section)

- Language: Detect (default), English, Georgian.
- Gemini: Georgian notes only (default), Every note, Never. Its line says plainly that those
  recordings go to Google, and shows whether the Gemini CLI was found.
- Microphone: the Windows default capture device (a device picker is left for later).
- Keep recordings with the task (default on). Off: the WAV is deleted once the words are in.
- "Try it": records 5 s and shows the words and how long each step took.

New `AppState` fields, all with defaults so state.json needs no migration: `VoiceLanguage`,
`VoiceGemini`, `VoiceKeepRecordings`. Each gets a `WorkspaceManager.SetX` and a `ctl` twin.

## Pieces

Deskbar.Core (pure, tested):

- `Voice/VoiceRoute`: from the setting and the detected language, which engine and which language.
- `Tasks/TaskAudio`: like `TaskImages` but for `task-audio/<task>/<stamp>.wav`. A recording is one
  markdown line, `[Recording 0:14](task-audio/<task>/<stamp>.wav)`. `Split` pulls those lines out
  for the thread's play chips, `Strip` removes them from what a Claude session is sent (next to
  `TaskService.ExpandImages`), `IsOurs` keeps the same narrow rules as pictures. `TaskService.Delete`
  removes `task-audio/<task>` with `task-images/<task>`.
- `Voice/GeminiReply`: parses the CLI's JSON into `Result<string>`.

Deskbar.Windows:

- `Voice/Recorder`: NAudio (MIT) WASAPI capture of the default device, converted to 16 kHz mono
  float for Whisper and 16-bit PCM for the WAV. Levels come out as an `IObservable<float>` for the
  meter. Stops at 5 minutes.
- `Voice/WhisperEngine`: Whisper.net with `Whisper.net.Runtime` (CPU, MIT, about 1.9 MB of native
  DLLs that ride inside the single-file exe), one `WhisperFactory` kept for the app's life, the
  threads rule above.
- `Voice/GeminiEngine`: starts the CLI as above and reads `GeminiReply`. It does NOT go through
  `ProgramStarter`: that start (DetachedLauncher) lets go of the program and cannot read its
  output, and the output is the whole point. It follows `ClaudeCli.cs`, which made the same call
  for `claude agents --json`: the child lives at most for the call's timeout and leaves nothing
  behind, so there is nothing for the Store build's breakaway to protect. Under the Store build the
  CLI is therefore a child of Deskbar's package for those seconds. The risk the review named: if the
  CLI writes a refreshed sign-in token under AppData, a packaged child's write lands in the
  package's private copy of AppData rather than the real one, and the user's own `gemini` in a
  terminal keeps the stale token. The CLI keeps its files in `%USERPROFILE%\.gemini`, outside the
  virtualised AppData folders, so this should not happen, but it is not measured on a packaged
  install. The process tree is killed on the timeout and on Esc.
- `Voice/SpeechModel`: downloads `ggml-small-q5_1.bin` from the whisper.cpp Hugging Face repo to
  `%LOCALAPPDATA%\Deskbar\models` (local, not roaming: it is 190 MB), with progress, a `.part` file
  and a SHA-256 check. `UpdateService.CopyWithProgress` is reused; its 10 s HttpClient is not.

Deskbar.App:

- `VoiceButton`: one builder used by the four boxes. It owns the states (idle, downloading,
  listening, writing), Ctrl+M, and Enter and Esc while listening, ahead of each box's own key
  handler. It inserts the text at the caret, with a space if the caret follows a word.
- The waiting recording reuses the picture row's pattern: `List<PendingRecording>` beside
  `taskAddImages`, `addImages`, `subtaskImages` and `pendingImages[id]`, saved in the same
  `describe` callback or `Post` path that saves pictures, and forgotten the same way on a refusal.
- The thread renders `TaskAudio.Split` lines as play chips under the bubble, played with
  `MediaPlayer`.

Store package: `AppxManifest.xml` gains `<DeviceCapability Name="microphone"/>`. The direct build
falls under Windows' "Let desktop apps access your microphone" switch; when capture fails because
of it, the box says so and offers the privacy page.

## Pull requests

1. The recorder, Whisper, the model download, the mic in all four boxes, the kept recording and its
   play chip, the Language and Keep recordings settings. English works end to end.
2. The Gemini route and its setting, with the fallback.

## Not in this cut

GPU runtimes (CUDA, Vulkan), the turbo model, a device picker, a global push-to-talk hotkey (a third
global hotkey needs its own case), compressing recordings (WAV is about 2 MB a minute), live
partial text while speaking.

## To measure live

- Georgian: a few real notes from the owner through Whisper small, Whisper pinned to `ka`, and Gemini.
- Whether detection between English and Georgian is right on short notes, and on mixed ones.
- The thread count on another CPU before trusting "half, at most 16".
