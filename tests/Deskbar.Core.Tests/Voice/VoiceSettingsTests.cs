using System.Text.Json;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// Voice notes' two settings (docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Settings"): AppState.VoiceLanguage
// and AppState.VoiceKeepRecordings, their WorkspaceManager setters and their pipe twins `voice-language` and `voice-keep`
// (RemoteControl.Voice.cs). A state.json from before them loads as Detect and keep, so no migration. Pull request 2 adds
// AppState.VoiceGemini and `voice-gemini`, which load as GeorgianOnly the same way.
public class VoiceSettingsTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static ControlReply Run(WorkspaceManager manager, params string[] args) => new RemoteControl(manager).Execute(args);

    // A scratch state folder per test, through the real store (its enum-as-string options included).
    static string Scratch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deskbar-voice-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void A_state_file_without_the_keys_loads_as_detect_and_keep()
    {
        var dir = Scratch();
        var empty = JsonSerializer.Serialize(new { Workspaces = Array.Empty<object>(), WorkspaceRules = Array.Empty<object>(), RenameRules = Array.Empty<object>(), Inventory = new { } });
        File.WriteAllText(Path.Combine(dir, "state.json"), empty);

        var state = new JsonPersistenceStore(dir).Load().Value;

        Assert.Equal(VoiceLanguage.Detect, state.VoiceLanguage);
        Assert.True(state.VoiceKeepRecordings);
        Assert.Equal(VoiceLanguage.Detect, AppState.Empty.VoiceLanguage);
        Assert.True(AppState.Empty.VoiceKeepRecordings);
    }

    [Fact]
    public void The_settings_survive_a_save_and_a_load()
    {
        var dir = Scratch();
        var store = new JsonPersistenceStore(dir);

        Assert.True(store.Save(AppState.Empty with { VoiceLanguage = VoiceLanguage.Georgian, VoiceKeepRecordings = false }).IsSuccess);
        var back = new JsonPersistenceStore(dir).Load().Value;

        Assert.Equal(VoiceLanguage.Georgian, back.VoiceLanguage);
        Assert.False(back.VoiceKeepRecordings);
        // Written as a word, not a number (the store's JsonStringEnumConverter), so a reordered enum cannot renumber it.
        Assert.Contains("\"Georgian\"", File.ReadAllText(Path.Combine(dir, "state.json")));
    }

    [Fact]
    public void Voice_language_sets_and_reports_the_language()
    {
        var manager = Started();
        Assert.Contains("\"voiceLanguage\": \"detect\"", Run(manager, "voice-language").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "voice-language", "georgian").ExitCode);
        Assert.Equal(VoiceLanguage.Georgian, manager.State.VoiceLanguage);
        Assert.Contains("\"voiceLanguage\": \"georgian\"", Run(manager, "voice-language", "status").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "voice-language", "English").ExitCode);
        Assert.Equal(VoiceLanguage.English, manager.State.VoiceLanguage);
    }

    [Fact]
    public void Voice_language_refuses_a_word_it_does_not_know_and_changes_nothing()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Failed, Run(manager, "voice-language", "french").ExitCode);
        Assert.Equal(VoiceLanguage.Detect, manager.State.VoiceLanguage);
    }

    [Fact]
    public void Voice_keep_turns_keeping_off_and_on()
    {
        var manager = Started();
        Assert.Contains("\"voiceKeep\": \"on\"", Run(manager, "voice-keep").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "voice-keep", "off").ExitCode);
        Assert.False(manager.State.VoiceKeepRecordings);
        Assert.Contains("\"voiceKeep\": \"off\"", Run(manager, "voice-keep", "status").Output);

        Assert.Equal(ControlReply.Failed, Run(manager, "voice-keep", "maybe").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "voice-keep", "on").ExitCode);
        Assert.True(manager.State.VoiceKeepRecordings);
    }

    [Fact]
    public void An_unchanged_setting_writes_nothing()
    {
        var manager = Started();
        var before = manager.State;

        Assert.True(manager.SetVoiceLanguage(VoiceLanguage.Detect).IsSuccess);
        Assert.True(manager.SetVoiceKeepRecordings(true).IsSuccess);

        Assert.Same(before, manager.State);
    }

    [Fact]
    public void Both_commands_are_in_the_usage()
    {
        Assert.Contains("voice-language", ControlUsage.LineFor("voice-language"));
        Assert.Contains("voice-keep", ControlUsage.LineFor("voice-keep"));
        Assert.Contains("voice-microphone", ControlUsage.LineFor("voice-microphone"));
        Assert.Contains("voice-screens", ControlUsage.LineFor("voice-screens"));
    }

    // --- screenshots while speaking (Deskbar task 7387962b) ---------------------------------------------------------------

    [Fact]
    public void Screenshots_are_off_until_turned_on_and_survive_a_save()
    {
        Assert.False(AppState.Empty.VoiceScreenshots);
        var dir = Scratch();
        Assert.True(new JsonPersistenceStore(dir).Save(AppState.Empty with { VoiceScreenshots = true }).IsSuccess);

        Assert.True(new JsonPersistenceStore(dir).Load().Value.VoiceScreenshots);
    }

    [Fact]
    public void Voice_screens_turns_screenshots_on_and_off()
    {
        var manager = Started();
        Assert.Contains("\"voiceScreens\": \"off\"", Run(manager, "voice-screens").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "voice-screens", "on").ExitCode);
        Assert.True(manager.State.VoiceScreenshots);
        Assert.Equal(ControlReply.Failed, Run(manager, "voice-screens", "sometimes").ExitCode);
        Assert.True(manager.State.VoiceScreenshots);
        Assert.Equal(ControlReply.Ok, Run(manager, "voice-screens", "off").ExitCode);
        Assert.False(manager.State.VoiceScreenshots);
    }

    // --- the microphone (Deskbar task 7387962b) ---------------------------------------------------------------------------

    static readonly Microphone Focusrite = new("{0.0.1.00000000}.{focusrite}", "Analogue 1 + 2 (2- Focusrite USB Audio)");
    static readonly Microphone Capture = new("{0.0.1.00000000}.{capture}", "Digital Audio Interface (4- USB Digital Audio)");
    static readonly IReadOnlyList<Microphone> Both = [Focusrite, Capture];

    static ControlReply RunWith(WorkspaceManager manager, IReadOnlyList<Microphone> present, params string[] args) =>
        new RemoteControl(manager, microphones: () => present).Execute(args);

    [Fact]
    public void A_state_file_without_the_key_records_from_the_windows_default()
    {
        Assert.Null(AppState.Empty.VoiceMicrophone);
        var dir = Scratch();
        var store = new JsonPersistenceStore(dir);
        Assert.True(store.Save(AppState.Empty with { VoiceMicrophone = Focusrite }).IsSuccess);

        Assert.Equal(Focusrite, new JsonPersistenceStore(dir).Load().Value.VoiceMicrophone);
    }

    [Theory]
    [InlineData("focusrite", "Analogue 1 + 2 (2- Focusrite USB Audio)")]
    [InlineData("DIGITAL AUDIO INTERFACE (4- USB DIGITAL AUDIO)", "Digital Audio Interface (4- USB Digital Audio)")]
    [InlineData("{0.0.1.00000000}.{capture}", "Digital Audio Interface (4- USB Digital Audio)")]
    public void A_word_picks_the_one_microphone_it_names(string word, string name) =>
        Assert.Equal(name, MicrophonePick.Resolve(Both, word).Value.Value.Name);

    [Fact]
    public void Default_picks_the_windows_default_and_an_unclear_word_picks_nothing()
    {
        Assert.True(MicrophonePick.Resolve(Both, "Default").Value.HasNoValue);
        // "USB" is in both names, and "webcam" in neither: a script never records from a guess.
        Assert.Contains("more than one", MicrophonePick.Resolve(Both, "usb").Error);
        Assert.Contains("Focusrite", MicrophonePick.Resolve(Both, "webcam").Error);
        Assert.Contains("no microphone", MicrophonePick.Resolve([], "focusrite").Error);
    }

    [Fact]
    public void Voice_microphone_sets_lists_and_reports_the_microphone()
    {
        var manager = Started();
        Assert.Contains("\"voiceMicrophone\": \"default\"", RunWith(manager, Both, "voice-microphone").Output);

        Assert.Equal(ControlReply.Ok, RunWith(manager, Both, "voice-microphone", "focusrite").ExitCode);
        Assert.Equal(Focusrite, manager.State.VoiceMicrophone);
        var list = RunWith(manager, Both, "voice-microphone", "list").Output;
        Assert.Contains("\"picked\": true", list);
        Assert.Contains("Digital Audio Interface", list);

        // Unplugged: still picked, and status says it is not there.
        var status = RunWith(manager, [Capture], "voice-microphone", "status").Output;
        Assert.Contains("Focusrite", status);
        Assert.Contains("\"present\": false", status);

        Assert.Equal(ControlReply.Failed, RunWith(manager, Both, "voice-microphone", "usb").ExitCode);
        Assert.Equal(Focusrite, manager.State.VoiceMicrophone);
        Assert.Equal(ControlReply.Ok, RunWith(manager, Both, "voice-microphone", "default").ExitCode);
        Assert.Null(manager.State.VoiceMicrophone);
    }

    [Fact]
    public void Picking_the_same_microphone_again_writes_nothing()
    {
        var manager = Started();
        Assert.True(manager.SetVoiceMicrophone(Focusrite).IsSuccess);
        var before = manager.State;

        Assert.True(manager.SetVoiceMicrophone(Focusrite with { }).IsSuccess);

        Assert.Same(before, manager.State);
    }

    // --- the Gemini setting (pull request 2) ---------------------------------------------------------------------------

    [Fact]
    public void A_state_file_without_the_gemini_key_loads_as_georgian_only()
    {
        var dir = Scratch();
        var empty = JsonSerializer.Serialize(new { Workspaces = Array.Empty<object>(), WorkspaceRules = Array.Empty<object>(), RenameRules = Array.Empty<object>(), Inventory = new { } });
        File.WriteAllText(Path.Combine(dir, "state.json"), empty);

        Assert.Equal(VoiceGemini.GeorgianOnly, new JsonPersistenceStore(dir).Load().Value.VoiceGemini);
        Assert.Equal(VoiceGemini.GeorgianOnly, AppState.Empty.VoiceGemini);
    }

    [Fact]
    public void The_gemini_setting_survives_a_save_and_a_load_as_a_word()
    {
        var dir = Scratch();

        Assert.True(new JsonPersistenceStore(dir).Save(AppState.Empty with { VoiceGemini = VoiceGemini.Never }).IsSuccess);

        Assert.Equal(VoiceGemini.Never, new JsonPersistenceStore(dir).Load().Value.VoiceGemini);
        Assert.Contains("\"Never\"", File.ReadAllText(Path.Combine(dir, "state.json")));
    }

    [Fact]
    public void Voice_gemini_sets_and_reports_the_setting()
    {
        var manager = Started();
        Assert.Contains("\"voiceGemini\": \"georgian\"", Run(manager, "voice-gemini").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "voice-gemini", "always").ExitCode);
        Assert.Equal(VoiceGemini.Always, manager.State.VoiceGemini);
        Assert.Contains("\"voiceGemini\": \"always\"", Run(manager, "voice-gemini", "status").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "voice-gemini", "Never").ExitCode);
        Assert.Equal(VoiceGemini.Never, manager.State.VoiceGemini);
    }

    [Fact]
    public void Voice_gemini_refuses_a_word_it_does_not_know_and_changes_nothing()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Failed, Run(manager, "voice-gemini", "sometimes").ExitCode);
        Assert.Equal(VoiceGemini.GeorgianOnly, manager.State.VoiceGemini);
    }

    [Fact]
    public void An_unchanged_gemini_setting_writes_nothing()
    {
        var manager = Started();
        var before = manager.State;

        Assert.True(manager.SetVoiceGemini(VoiceGemini.GeorgianOnly).IsSuccess);

        Assert.Same(before, manager.State);
    }

    [Fact]
    public void Voice_gemini_is_in_the_usage()
    {
        Assert.Contains("voice-gemini", ControlUsage.LineFor("voice-gemini"));
    }
}
