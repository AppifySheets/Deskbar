using System.Text.Json;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// Voice notes' two settings (docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Settings"): AppState.VoiceLanguage
// and AppState.VoiceKeepRecordings, their WorkspaceManager setters and their pipe twins `voice-language` and `voice-keep`
// (RemoteControl.Voice.cs). A state.json from before them loads as Detect and keep, so no migration.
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
    }
}
