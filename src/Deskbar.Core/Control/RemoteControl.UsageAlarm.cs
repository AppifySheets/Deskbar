using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// THE USAGE ALARM'S PIPE FORMS (step 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2; Core's
// UsageAlarm has the signals, the App's ClaudeSessions.Alarm.cs runs them every 30 seconds).
//
//   usage-alarm                                  every signal now: its value, what it trips at, whether it is tripped
//   usage-alarm <signal> <value>|off|default     one signal's threshold (AppState.UsageAlarm)
//   usage-alarm test <signal>                    a trip by hand, handed to the usage investigator like a real one
//
// The hold (section 3, `usage-hold off`) comes with the usage pacing design's step 3.
public sealed partial class RemoteControl
{
    // The latest check, or, before the first sum after a start, the thresholds alone.
    ControlReply UsageAlarmShow() =>
        WithSessions(c => c.UsageAlarmChecks() is { Count: > 0 } checks
            ? Success(new { usageAlarm = checks.Select(UsageAlarm.Describe).ToArray() })
            : Success(new { usageAlarm = DescribeAlarmThresholds(), note = "not summed yet since Deskbar started" }));

    // Each signal's threshold in force, as `usage-alarm <signal> <value>` answers.
    string[] DescribeAlarmThresholds() =>
        UsageAlarm.All.Select(signal => UsageAlarm.Threshold(manager.State.UsageAlarm, signal) is { } threshold
                ? $"{UsageAlarm.Name(signal)}: trips at {threshold.ToString("0.##", CultureInfo.InvariantCulture)}"
                : $"{UsageAlarm.Name(signal)}: off")
            .ToArray();

    // `usage-alarm <signal> <value>|off|default`: UsageAlarm.Set checks it, the next 30-second check reads it.
    ControlReply UsageAlarmSet(string signal, string value) =>
        Reply(manager.SetUsageAlarm(signal, value), () => new { usageAlarm = DescribeAlarmThresholds() });

    // `usage-alarm test <signal>`: an unknown name is refused here; a known one goes to the App, which hands its trip to
    // the investigator and says what that decided (a new investigation, a line on the open one, a digest only).
    ControlReply UsageAlarmTest(string signal) =>
        UsageAlarm.Named(signal)
            .ToResult($"'{signal}' is not a usage alarm signal; the signals are {string.Join(", ", UsageAlarm.All.Select(UsageAlarm.Name))}")
            .Match(
                found => WithSessions(c => c.UsageAlarmTest(found).Match(said => Success(new { usageAlarm = said }), ControlReply.Fail)),
                ControlReply.Fail);
}
