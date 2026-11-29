using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests;

// THE USAGE ALARM'S PIPE FORMS (step 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2;
// RemoteControl.UsageAlarm.cs): `usage-alarm` shows the latest check (or the thresholds before the first sum),
// `usage-alarm <signal> <value>|off|default` sets a threshold in AppState.UsageAlarm, and `usage-alarm test <signal>` hands
// a trip to the app. The app's half is faked: the checks it would have and the signals it was asked to test.
public sealed class RemoteControlUsageAlarmTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    // What the fake app half was asked to test.
    readonly List<UsageSignal> tested = [];

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    ControlReply Run(WorkspaceManager manager, IReadOnlyList<AlarmCheck> checks, params string[] args) =>
        new RemoteControl(manager, longPath: p => p,
                taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
                {
                    UsageAlarmChecks = () => checks,
                    UsageAlarmTest = signal => { tested.Add(signal); return Result.Success("Task 1234 holds the investigation"); },
                })
            .Execute(args);

    ControlReply Run(WorkspaceManager manager, params string[] args) => Run(manager, [], args);

    static JsonElement Json(ControlReply reply)
    {
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        return JsonDocument.Parse(reply.Output).RootElement;
    }

    static string[] Lines(JsonElement reply) =>
        reply.GetProperty("usageAlarm").EnumerateArray().Select(line => line.GetString()!).ToArray();

    // --- usage-alarm ---

    [Fact]
    public void Before_the_first_sum_it_shows_the_thresholds_and_says_so()
    {
        var reply = Json(Run(Started(), "usage-alarm"));

        var lines = Lines(reply);
        Assert.Equal(6, lines.Length);
        Assert.Equal("fast-burn: trips at 15", lines[0]);
        Assert.Equal("spent-elsewhere: trips at 10", lines[5]);
        Assert.Contains("not summed yet", reply.GetProperty("note").GetString());
    }

    [Fact]
    public void After_a_sum_it_shows_each_check()
    {
        var checks = new[]
        {
            new AlarmCheck(UsageSignal.FastBurn, 21.7, 15, "21.7 points in 15 minutes"),
            new AlarmCheck(UsageSignal.Runaway, 2, null, "one session spent 2.0 points in 15 minutes (abcdefgh)"),
        };

        var lines = Lines(Json(Run(Started(), checks, "usage-alarm")));

        Assert.Equal(["fast-burn: 21.7 points in 15 minutes (trips at 15, TRIPPED)",
            "runaway: one session spent 2.0 points in 15 minutes (abcdefgh) (off)"], lines);
    }

    // --- usage-alarm <signal> <value> ---

    [Fact]
    public void Setting_a_threshold_keeps_it_and_answers_with_every_threshold()
    {
        var manager = Started();

        var lines = Lines(Json(Run(manager, "usage-alarm", "fast-burn", "20")));

        Assert.Contains("fast-burn: trips at 20", lines);
        Assert.Equal(20, UsageAlarm.Threshold(manager.State.UsageAlarm, UsageSignal.FastBurn));
    }

    [Fact]
    public void Off_turns_a_signal_off_and_default_puts_it_back()
    {
        var manager = Started();

        Assert.Contains("runaway: off", Lines(Json(Run(manager, "usage-alarm", "runaway", "off"))));
        Assert.Null(UsageAlarm.Threshold(manager.State.UsageAlarm, UsageSignal.Runaway));

        Assert.Contains("runaway: trips at 6", Lines(Json(Run(manager, "usage-alarm", "runaway", "default"))));
        Assert.Equal(6, UsageAlarm.Threshold(manager.State.UsageAlarm, UsageSignal.Runaway));
    }

    [Theory]
    [InlineData("early-limit", "120", "at most 100")]
    [InlineData("fast-burn", "0", "above 0")]
    [InlineData("fast-burn", "lots", "above 0")]
    [InlineData("boo", "3", "the signals are fast-burn")]
    public void A_bad_signal_or_value_is_refused_and_nothing_is_kept(string signal, string value, string said)
    {
        var manager = Started();

        var reply = Run(manager, "usage-alarm", signal, value);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains(said, reply.Output);
        Assert.Null(manager.State.UsageAlarm);
    }

    // --- usage-alarm test <signal> ---

    [Fact]
    public void A_test_hands_the_signal_to_the_app_and_says_what_it_did()
    {
        var reply = Json(Run(Started(), "usage-alarm", "test", "reload-storm"));

        Assert.Equal([UsageSignal.ReloadStorm], tested);
        Assert.Equal("Task 1234 holds the investigation", reply.GetProperty("usageAlarm").GetString());
    }

    [Fact]
    public void A_test_of_an_unknown_signal_is_refused_before_the_app()
    {
        var reply = Run(Started(), "usage-alarm", "test", "boo");

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("not a usage alarm signal", reply.Output);
        Assert.Empty(tested);
    }

    [Fact]
    public void The_usage_lists_the_three_forms()
    {
        var usage = ControlUsage.LineFor("usage-alarm");

        Assert.Contains("usage-alarm test <signal>", usage);
        Assert.Contains("usage-alarm <signal>", usage);
    }
}
