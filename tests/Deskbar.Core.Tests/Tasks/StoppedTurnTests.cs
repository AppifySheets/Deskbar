using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The Stop button (task e58a63c4): Deskbar ends a background session's turn with `claude stop` and a bare resume, the way
// Esc ends one in a terminal. `claude stop` writes no "[Request interrupted by user]" entry, so the transcript ends on the
// prompt and reads as cut off; the stopped turn's id is kept on the session (TaskSession.StoppedTurn) so that no later
// resume tells the session to continue the work Petre stopped. These pin that rule, the board change and the file.
public sealed class StoppedTurnTests : IDisposable
{
    // A prompt with no reply yet, as the transcript stands right after a stop mid-reply (measured 2026-11-29).
    const string Prompt = """{"type":"user","uuid":"turn-1","message":{"role":"user","content":"Write a 1200-word story"}}""";
    const string NextPrompt = """{"type":"user","uuid":"turn-2","message":{"role":"user","content":"And another"}}""";
    const string Cost = """{"type":"cost-state"}""";

    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-stopped-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    // --- the transcript ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_stopped_turn_is_finished_although_it_has_no_reply()
    {
        Assert.True(ClaudeTranscript.WasCutOff([Prompt, Cost], []));
        Assert.False(ClaudeTranscript.WasCutOff([Prompt, Cost], ["turn-1"]));
    }

    // Once the session has a new turn, the stop is history: a new prompt cut off is cut off.
    [Fact]
    public void Only_the_last_turn_is_compared() =>
        Assert.True(ClaudeTranscript.WasCutOff([Prompt, NextPrompt], ["turn-1"]));

    [Fact]
    public void The_last_turn_id_is_the_last_user_or_assistant_entrys_uuid()
    {
        Assert.Equal("turn-2", ClaudeTranscript.LastTurnId([Prompt, NextPrompt, Cost]).GetValueOrDefault());
        Assert.True(ClaudeTranscript.LastTurnId([Cost]).HasNoValue);
        Assert.True(ClaudeTranscript.LastTurnId(["""{"type":"user","message":{"role":"user","content":"no uuid"}}"""]).HasNoValue);
    }

    // --- the board and the file ----------------------------------------------------------------------------------------

    static readonly DateTimeOffset Clock = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid Ws = Guid.Parse("11111111-1111-1111-1111-111111111111");

    static (TaskBoard Board, Guid Id) WithSession(string session)
    {
        var id = Guid.NewGuid();
        var board = TaskBoard.Empty.Create("Fix the bar", Ws,
            new TaskSession(session, @"C:\repos\Deskbar", Clock, Maybe<DateTimeOffset>.None), Clock, id).Value.Board;
        return (board, id);
    }

    [Fact]
    public void The_board_keeps_the_stopped_turn_on_its_session_and_an_unknown_session_changes_nothing()
    {
        var (board, id) = WithSession("s1");

        var stopped = board.TurnStopped("s1", "turn-1");
        Assert.Equal("turn-1", stopped.Tasks.Single(t => t.Id == id).Sessions.Single().StoppedTurn.GetValueOrDefault());

        // The same stop again, or a session no task has, leaves the very same board (nothing to save).
        Assert.Same(stopped, stopped.TurnStopped("s1", "turn-1"));
        Assert.Same(board, board.TurnStopped("other", "turn-1"));
    }

    // Every resume rejoins the session through the SessionStart hook with a fresh entry (review finding: it used to drop the
    // stopped turn, so the resume after the next reboot told the session to continue the stopped work).
    [Fact]
    public void A_rejoin_with_a_fresh_entry_keeps_the_stopped_turn()
    {
        var (board, id) = WithSession("s1");
        var fresh = new TaskSession("s1", @"C:\repos\Deskbar", Clock.AddMinutes(5), Maybe<DateTimeOffset>.None);

        var rejoined = board.TurnStopped("s1", "turn-1").Rejoin(id, fresh, Clock.AddMinutes(5)).Value;

        Assert.Equal("turn-1", rejoined.Tasks.Single(t => t.Id == id).Sessions.Single().StoppedTurn.GetValueOrDefault());
    }

    [Fact]
    public void The_stopped_turn_survives_a_save_and_a_load()
    {
        var (board, id) = WithSession("s1");
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(board.TurnStopped("s1", "turn-1")).IsSuccess);
        var loaded = store.Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal("turn-1", loaded.Value.Tasks.Single(t => t.Id == id).Sessions.Single().StoppedTurn.GetValueOrDefault());
    }

    // A session never stopped writes no key, so the files of everyone who never presses Stop stay as they were.
    [Fact]
    public void A_session_never_stopped_writes_no_key()
    {
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(WithSession("s1").Board).IsSuccess);
        Assert.DoesNotContain("stoppedTurn", string.Concat(Directory.GetFiles(dir, "*.json").Select(File.ReadAllText)),
            StringComparison.OrdinalIgnoreCase);
    }
}
