using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task 86347515: the model on a task's page: its name (SessionModels), where the transcript says it (ClaudeChat), and the
// walk through Claude Code's picker that changes it (ModelSwitch), against a fake that draws the screens measured with 2.1.355.
public sealed class SessionModelTests
{
    [Theory]
    [InlineData("claude-opus-5-6", "Opus 5.6")]
    [InlineData("claude-opus-5", "Opus 5")]
    [InlineData("claude-haiku-4-5-20251001", "Haiku 4.5")]
    [InlineData("claude-opus-4-20250514", "Opus 4")]
    [InlineData("claude-sonnet-5-6[1m]", "Sonnet 5.6")]
    [InlineData("us.anthropic.claude-fable-5-2", "Fable 5.2")]
    [InlineData("some-other-model", "some-other-model")]
    public void A_models_id_reads_as_people_say_it(string id, string name) => Assert.Equal(name, SessionModels.NameOf(id).Value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<synthetic>")]
    public void No_model_has_no_name(string? id) => Assert.True(SessionModels.NameOf(id).HasNoValue);

    [Theory]
    [InlineData("<local-command-stdout>Set model to `Haiku 5.5` for this session only</local-command-stdout>", "Haiku 5.5")]
    [InlineData("<local-command-stdout>Set model to `Sonnet 5.6` and saved as your default for new sessions</local-command-stdout>", "Sonnet 5.6")]
    [InlineData("<local-command-stdout>Set model to `claude-opus-5-5`</local-command-stdout>", "Opus 5.5")]
    [InlineData("it said <local-command-stdout>Set model to `Haiku 5.5` for this session only</local-command-stdout>", null)]
    [InlineData("Set model to `Haiku 5.5` for this session only", null)]
    [InlineData("<local-command-stdout>Compacted </local-command-stdout>", null)]
    public void A_model_command_says_what_it_set(string words, string? name) => Assert.Equal(name, SessionModels.SetIn(words).GetValueOrDefault());

    static string Reply(string model, bool side = false) =>
        $$$"""{"type":"assistant","isSidechain":{{{(side ? "true" : "false")}}},"uuid":"{{{Guid.NewGuid()}}}","message":{"id":"m","model":"{{{model}}}","role":"assistant","content":[{"type":"text","text":"Hi"}]}}""";

    const string SetHaiku = """{"type":"user","isSidechain":false,"message":{"role":"user","content":"<local-command-stdout>Set model to `Haiku 5.5` for this session only</local-command-stdout>"}}""";

    [Fact]
    public void The_transcripts_last_word_is_the_model()
    {
        Assert.True(ClaudeChat.ProgressOf([]).Model.HasNoValue);
        Assert.Equal("Opus 5.6", ClaudeChat.ProgressOf([Reply("claude-opus-5-5"), Reply("claude-opus-5-6")]).Model.Value);
        // A `/model` counts before any reply on the new model; a reply after it has the last word again.
        Assert.Equal("Haiku 5.5", ClaudeChat.ProgressOf([Reply("claude-opus-5-6"), SetHaiku]).Model.Value);
        Assert.Equal("Sonnet 5.6", ClaudeChat.ProgressOf([SetHaiku, Reply("claude-sonnet-5-6")]).Model.Value);
        // Claude Code's own made-up lines and a subagent's replies say nothing about it.
        Assert.Equal("Opus 5.6", ClaudeChat.ProgressOf([Reply("claude-opus-5-6"), Reply("<synthetic>"), Reply("claude-haiku-5-5", side: true)]).Model.Value);
        Assert.NotEqual(ChatProgress.None with { Model = "Opus 5.6" }, ChatProgress.None with { Model = "Opus 5.5" });
    }

    // ---- the picker -----------------------------------------------------------------------------------------------------

    static ModelChoice Pick(string alias) => SessionModels.FromName(alias).Value;

    static Task NoWait(TimeSpan _) => Task.CompletedTask;

    // A background session as `claude attach` shows it: every key repaints the whole screen from cursor-home.
    sealed class FakePicker : IAttachedTerminal
    {
        public IReadOnlyList<string> Models { get; init; } = ["Default (recommended)  Opus 5.6 · For complex work", "Opus 5.6", "Fable 5.2", "Sonnet 5.6", "Haiku 5.5"];
        public int Cursor { get; set; } = 1;
        public bool SessionOnly { get; init; } = true;
        public bool Confirms { get; init; } = true;
        public int LostArrows { get; set; }
        // Whether typing the command brings its menu up: not with a draft in the prompt or a question on the screen.
        public bool MenuShown { get; init; } = true;
        // A repaint cut off in the middle after every whole one, as a read in the middle of a turn finds it: chat rows only.
        public bool Torn { get; init; }
        public string Chat { get; set; } = "> hi";
        public List<string> Keys { get; } = [];
        string state = "prompt";

        public FakePicker() => Paint(["> hi"]);

        string output = "";
        int reads;

        // Torn: every read finds the output longer, ending in a frame that has got no further than an old answer in the chat.
        public string Output => Torn ? output + "\u001b[H" + new string(' ', ++reads) + "\r\n  ⎿  Set model to Sonnet 5.6 for this session only\r\n" : output;

        void Paint(IReadOnlyList<string> rows) =>
            output += "\u001b[H" + string.Concat(rows.Select(row => row + "\u001b[K\r\n")) + "\u001b[42C";

        void Draw() => Paint(state switch
        {
            "picker" =>
            [
                Chat, new string('▔', 120), "  Select model", "  Your pick is the default for new sessions. For other models, use --model.", "",
                .. Models.Select((model, i) => $"  {(i == Cursor ? "❯" : " ")} {i + 1}.  {model}{(i == 1 ? " ✔" : "")}           For something"),
                "    ▸   More models", "  ◐ Medium effort (default) ←/→ to adjust",
                $"  ↑/↓ to navigate · {(SessionOnly ? "s to use this session only · " : "")}enter to save · esc to cancel",
            ],
            "confirm" =>
            [
                Chat, new string('▔', 120), "  Switch model?", "  Your next response will be slower and use more tokens", "",
                $"  ❯ 1. Yes, switch to {Models[Cursor]}", "    2. No, go back", "  enter to confirm · esc to cancel",
            ],
            "typed" when MenuShown =>
            [
                Chat, new string('─', 120), "❯\u00a0/model", new string('─', 120),
                "  ❯ /model                                        Switch model (currently Opus 5.6)", "    /model-notes      Something else",
            ],
            _ => [Chat, new string('─', 120), "❯ ", new string('─', 120), "  ⏵⏵ auto mode on (shift+tab to cycle)"],
        });

        public void Send(string keys)
        {
            Keys.Add(keys);
            switch (state, keys)
            {
                case ("prompt", "/model"): state = "typed"; break;
                case ("typed", "\r"): state = "picker"; break;
                case ("picker", "\u001b[A" or "\u001b[B") when LostArrows-- > 0: break;
                case ("picker", "\u001b[A"): Cursor--; break;
                case ("picker", "\u001b[B"): Cursor++; break;
                case ("picker", "s") when Confirms: state = "confirm"; break;
                case ("picker", "s"):
                case ("confirm", "\r"):
                    state = "prompt";
                    Chat = $"  ⎿  Set model to {Models[Cursor]} for this session only";
                    break;
                case ("picker" or "confirm", "\u001b"): state = "prompt"; break;
                case ("typed", "\u007f\u007f\u007f\u007f\u007f\u007f"): state = "prompt"; break;
                default: throw new InvalidOperationException($"{keys} pressed at the {state}");
            }
            Draw();
        }

        public bool Closed => state == "prompt";

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData("sonnet", "Sonnet 5.6", true)]
    [InlineData("haiku", "Haiku 5.5", false)]
    [InlineData("opus", "Opus 5.6", false)]
    public async Task A_pick_walks_to_the_family_and_takes_it_for_this_session_only(string alias, string name, bool confirms)
    {
        var session = new FakePicker { Confirms = confirms };
        Assert.Equal(name, (await ModelSwitch.To(session, Pick(alias), NoWait)).Value);
        Assert.Contains("s", session.Keys);
        // Enter on the picker would make it the default for every new session: the only Enters are the command's and the confirmation's.
        Assert.Equal(confirms ? 2 : 1, session.Keys.Count(key => key == "\r"));
        Assert.True(session.Closed);
    }

    [Fact]
    public async Task It_goes_up_too_survives_a_lost_key_and_takes_the_newest_version()
    {
        var session = new FakePicker { Models = ["Default (recommended)", "Opus 5.6", "Fable 5.2", "Opus 5.5"], Cursor = 3, LostArrows = 1 };
        Assert.Equal("Opus 5.6", (await ModelSwitch.To(session, Pick("opus"), NoWait)).Value);
    }

    // Reads that end in the middle of a repaint, with an older pick of the same model still in the chat, are not taken for the
    // answer: the confirmation is still waited for and pressed.
    [Fact]
    public async Task A_repaint_cut_off_in_the_middle_is_not_read_as_the_screen()
    {
        var session = new FakePicker { Torn = true, Chat = "  ⎿  Set model to Sonnet 5.6 for this session only" };
        Assert.Equal("Sonnet 5.6", (await ModelSwitch.To(session, Pick("sonnet"), NoWait)).Value);
        Assert.Equal(2, session.Keys.Count(key => key == "\r"));
        Assert.True(session.Closed);
    }

    // Enter waits for the command's own row, and a cursor that never moves is given up on after two presses.
    [Fact]
    public async Task No_blind_keys()
    {
        var draft = new FakePicker { MenuShown = false };
        Assert.Contains("did not take", (await ModelSwitch.To(draft, Pick("sonnet"), NoWait)).Error);
        Assert.DoesNotContain("\r", draft.Keys);
        Assert.True(draft.Closed);

        var stuck = new FakePicker { LostArrows = 100 };
        Assert.Contains("did not reach", (await ModelSwitch.To(stuck, Pick("haiku"), NoWait)).Error);
        Assert.Equal(["/model", "\r", "\u001b[B", "\u001b[B", "\u001b"], stuck.Keys);
    }

    // Nothing is saved as the person's default, and nothing stays open, where the session cannot do what was asked.
    [Fact]
    public async Task Without_the_session_only_key_or_the_model_nothing_changes_and_the_picker_is_closed()
    {
        var older = new FakePicker { SessionOnly = false };
        Assert.Contains("nothing was changed", (await ModelSwitch.To(older, Pick("sonnet"), NoWait)).Error);
        Assert.True(older.Closed);
        Assert.DoesNotContain("s", older.Keys);

        var without = new FakePicker { Models = ["Default (recommended)", "Opus 5.6"] };
        Assert.Contains("does not offer Fable", (await ModelSwitch.To(without, Pick("fable"), NoWait)).Error);
        Assert.True(without.Closed);
    }

    [Fact]
    public async Task A_question_in_the_session_stops_the_keys()
    {
        var waiting = new FakePicker();
        Assert.Equal(ModelSwitch.QuestionWaits, (await ModelSwitch.To(waiting, Pick("sonnet"), NoWait, () => true)).Error);
        Assert.Empty(waiting.Keys);

        // One that comes up while the picker is open: no more keys, not even the Esc, which would answer it.
        var later = new FakePicker();
        Assert.Equal(ModelSwitch.QuestionWaits, (await ModelSwitch.To(later, Pick("haiku"), NoWait, () => later.Keys.Count >= 3)).Error);
        Assert.Equal(3, later.Keys.Count);
    }
}
