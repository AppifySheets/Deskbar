using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task c1c2d155: Remote Control turned on in a running session from its task's window (SessionRemoteControl). The
// link read off the screen and off the job's state.json, and the typing against a fake attached terminal that behaves as
// the probes on Claude Code 2.1.348 did: the command, the first-time dialog or none, then the link.
public sealed class SessionRemoteControlTests
{
    const string Printed = "  /remote-control is active · Continue here, on your phone, or at https://claude.ai/code/session_01AcAcQUcugioWUZx4iY4vYQ";
    const string Url = "https://claude.ai/code/session_01AcAcQUcugioWUZx4iY4vYQ";

    [Fact]
    public void The_link_is_read_through_escape_codes() =>
        // A colour change in the middle of the link splits it in the raw text; the stripped text has it whole.
        Assert.Equal(Url, SessionRemoteControl.LinkIn("\u001b[38;2;136;136;136m" + Printed.Replace("session_", "sess\u001b[0mion_") + "\u001b[K")
            .GetValueOrDefault(""));

    [Fact]
    public void The_last_link_on_the_screen_wins() =>
        Assert.Equal(Url, SessionRemoteControl.LinkIn("https://claude.ai/code/session_older\r\n" + Printed).GetValueOrDefault(""));

    [Fact]
    public void A_screen_without_a_link_has_none() =>
        Assert.True(SessionRemoteControl.LinkIn("❯ reply ok\r\n● ok").HasNoValue);

    [Fact]
    public void The_bridge_in_state_json_gives_the_link() =>
        Assert.Equal(Url, SessionRemoteControl.BridgeLink("""{"state":"done","bridgeSessionId":"cse_01AcAcQUcugioWUZx4iY4vYQ"}""").GetValueOrDefault(""));

    [Theory]
    [InlineData("""{"state":"done"}""")]
    [InlineData("""{"bridgeSessionId":null}""")]
    [InlineData("""{"bridgeSessionId":"cse_"}""")]
    [InlineData("""{"bridgeSessionId":"cse_01/../x"}""")]
    [InlineData("""{"bridgeSessionId":"other_01Ac"}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    public void No_bridge_or_a_strange_one_gives_no_link(string json) =>
        Assert.True(SessionRemoteControl.BridgeLink(json).HasNoValue);

    // ---- the typing ----

    // A session as the probes saw it: the command and Enter, then the dialog when `asks`, then the link once the dialog's
    // Enter came (or at once without it). `silent` prints nothing ever; `replayLink` puts an older link in the replay.
    sealed class FakeSession(bool asks, bool silent = false, bool replayLink = false) : IAttachedTerminal
    {
        public string Output { get; private set; } = "\u001b[2J❯ reply ok\r\n● ok\r\n"
            + (replayLink ? "/remote-control is active · https://claude.ai/code/session_older\r\n" : "");
        public List<string> Sent { get; } = [];
        bool asking;

        public void Send(string keys)
        {
            Sent.Add(keys);
            if (silent) return;
            if (keys == SessionRemoteControl.Enter && Sent.Count == 2)
            {
                if (asks)
                {
                    asking = true;
                    Output += "Remote Control\r\n  ❯ 1. Enable Remote Control  Opens a secure connection to claude.ai.\r\n    2. Never mind";
                }
                else Output += Printed;
            }
            else if (keys == SessionRemoteControl.Enter && asking)
            {
                asking = false;
                Output += "\u001b[2J" + Printed;
            }
        }

        public void Dispose() { }
    }

    static Task NoWait(TimeSpan _) => Task.CompletedTask;

    [Fact]
    public async Task Without_the_dialog_the_command_alone_gives_the_link()
    {
        var session = new FakeSession(asks: false);
        var on = await SessionRemoteControl.TurnOn(session, NoWait);
        Assert.Equal(Url, on.Value);
        Assert.Equal([SessionRemoteControl.Command, SessionRemoteControl.Enter], session.Sent);
    }

    [Fact]
    public async Task The_first_time_dialog_is_answered_with_Enable()
    {
        var session = new FakeSession(asks: true);
        var on = await SessionRemoteControl.TurnOn(session, NoWait);
        Assert.Equal(Url, on.Value);
        Assert.Equal([SessionRemoteControl.Command, SessionRemoteControl.Enter, SessionRemoteControl.Enter], session.Sent);
    }

    [Fact]
    public async Task An_older_link_in_the_replay_is_not_taken_for_the_new_one()
    {
        var session = new FakeSession(asks: false, silent: true, replayLink: true);
        var on = await SessionRemoteControl.TurnOn(session, NoWait);
        Assert.True(on.IsFailure);
    }

    [Fact]
    public async Task Nothing_coming_back_fails_and_closes_what_may_be_open_with_Esc()
    {
        var session = new FakeSession(asks: false, silent: true);
        var on = await SessionRemoteControl.TurnOn(session, NoWait);
        Assert.True(on.IsFailure);
        Assert.Equal(SessionRemoteControl.Escape, session.Sent[^1]);
        // Never a second Enter with nothing on the screen to answer: it would send the session an empty prompt.
        Assert.Single(session.Sent, keys => keys == SessionRemoteControl.Enter);
    }
}
