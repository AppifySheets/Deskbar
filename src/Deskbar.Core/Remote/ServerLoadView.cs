using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// WHAT ONE PAIRED SERVER'S BUTTON ON THE BAR'S STATS LINE SHOWS (server-first placement PR 2, design B of the mockup
// .claude-mockups/server-load/server-load-buttons.html, chosen by Petre). The bar draws it (FloatingBar.ServerLoad.cs); every
// decision about it is made here, from the server's link and its last load report, so a unit test can pin each state
// without a window:
//
//   * the tag, two characters from the machine name (TagOf);
//   * three levels, CPU, memory and disk, 0..100, each drawn as a bar filled from the bottom in its stat's hue;
//   * the look: Normal, Busy (the server's own busy verdict is set: amber wash and rim), or Unreachable (the link is not
//     connected, or no current report: none since this connection began, or the last one older than Stale; greyed,
//     hollow bars);
//   * whether the tasks panel's server filter is on this server (blue rim and tag), which overlays any look;
//   * the tooltip's lines.
public enum ServerLoadLook { Normal, Busy, Unreachable }

public sealed record ServerLoadView(
    Guid Server,
    string Tag,
    double Cpu,
    double Memory,
    double Disk,
    ServerLoadLook Look,
    bool Filtered,
    ValueList<string> Tip);

public static class ServerLoadViews
{
    // The tooltip's last line, saying what the click does (TasksBoard.ShowOnServer).
    public const string ClickLine = "Click to show its tasks";

    /// <summary>
    /// How old a report may be, by its arrival on this PC (ServerLink.LoadAt), and still show as current. Three reports'
    /// worth (one every 15 s), so one lost report does not grey the button, and a server that stopped reporting while its
    /// link stays up (its counters gone, or a build that sends none) does not show a load from minutes ago as now.
    /// </summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The button's two-character tag, from the machine name, in capitals. A name ending in digits gives its last two
    /// ("IT-PC094" is "94"); a name ending in one digit gives the first letter of its significant part and that digit
    /// ("VPS-1" is "V1"), because a lone digit reads as a count; otherwise the first two letters of the significant part.
    /// The significant part is the last dash-, dot- or space-separated piece that has a letter in it, after a domain is cut
    /// off ("build.example.com" is "BU", "DESKTOP-EUMPUNP" is "EU": the generic first word is the same on every Windows PC).
    /// A name with nothing usable gives "?".
    /// </summary>
    public static string TagOf(string machine)
    {
        var name = machine.Trim();
        // A domain or tailnet name: the host part alone.
        var host = name.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var digits = new string(host.Reverse().TakeWhile(char.IsAsciiDigit).Reverse().ToArray());
        var pieces = host.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        var significant = pieces.LastOrDefault(p => p.Any(char.IsLetter)) ?? "";
        var letters = new string(significant.Where(char.IsLetterOrDigit).ToArray());
        return digits.Length switch
        {
            >= 2 => digits[^2..],
            1 when letters.Length > 0 && char.IsLetter(letters[0]) => $"{letters[0]}{digits}".ToUpperInvariant(),
            1 => digits,
            _ => letters.Length switch
            {
                0 => "?",
                1 => letters.ToUpperInvariant(),
                _ => letters[..2].ToUpperInvariant(),
            },
        };
    }

    /// <summary>
    /// The button for one paired server: its link, whether the tasks panel's server filter is on it now, and the time now
    /// (for "Unreachable since", which names the day too once it is not today, and for the report's age). A server not
    /// connected, or connected with no current report (none since this connection began, or the last older than Stale), is
    /// Unreachable: there is nothing current to draw, and its last readings (if any) go in the tooltip.
    /// </summary>
    public static ServerLoadView Of(ServerLink server, bool filtered, DateTimeOffset now)
    {
        var tag = TagOf(server.Machine);
        var connected = server.Status.State == LinkState.Connected;
        var current = server.LoadAt is { } arrived && now - arrived <= Stale;
        if (!connected || server.Load.HasNoValue || !current)
            return new ServerLoadView(server.Id, tag, 0, 0, 0, ServerLoadLook.Unreachable, filtered, UnreachableTip(server, now));
        var load = server.Load.Value;
        return new ServerLoadView(server.Id, tag, Level(load.Cpu), Level(MemoryPercent(load)), Level(load.Disk),
            load.Busy is null ? ServerLoadLook.Normal : ServerLoadLook.Busy, filtered, Tip(server.Machine, load));
    }

    // The readings in words, as this PC's own tooltip says them (StatsStrip.TipText), then Claude's share and the click.
    static ValueList<string> Tip(string machine, HostLoad load) =>
        new[]
        {
            machine,
            Inv($"CPU {load.Cpu:0}%"),
            Inv($"Memory {MemoryPercent(load):0}%, {Gigabytes(load.MemoryUsed)} of {Gigabytes(load.MemoryTotal)} GB in use"),
            Inv($"Disk {load.Disk:0}% active"),
            load.Steal is { } steal ? Inv($"CPU steal {steal:0}%") : "",
            Inv($"{Sessions(load.ClaudeSessions)} ({load.ClaudeWorking} working), {Gigabytes(load.ClaudeMemory)} GB of memory"),
            // The cap is about sessions in a turn, as on this PC: idle ones waiting for an answer take no slot.
            load.ClaudeWorking >= load.Cap ? Inv($"At its cap of {load.Cap}: it takes no more sessions now") : "",
            load.Busy is { } busy ? $"Busy: {busy}" : "",
            ClickLine,
        }.Where(line => line.Length > 0).ToValueList();

    static ValueList<string> UnreachableTip(ServerLink server, DateTimeOffset now) =>
        new[]
        {
            server.Machine,
            server.Status.State == LinkState.Connected ? "No load report yet"
            : server.LastSeen is { } seen ? $"Unreachable since {Since(seen, now)}"
            : "Not connected yet",
            server.Load.Map(load => Inv($"Last seen: CPU {load.Cpu:0}%, memory {MemoryPercent(load):0}%, disk {load.Disk:0}%"))
                .GetValueOrDefault(""),
            ClickLine,
        }.Where(line => line.Length > 0).ToValueList();

    // The clock time in this PC's zone, with the day in front once it is not today.
    static string Since(DateTimeOffset seen, DateTimeOffset now)
    {
        var local = seen.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
    }

    static string Sessions(int n) => n == 1 ? "1 Claude session" : Inv($"{n} Claude sessions");

    static double MemoryPercent(HostLoad load) => load.MemoryTotal <= 0 ? 0 : 100.0 * load.MemoryUsed / load.MemoryTotal;

    static double Level(double percent) => Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100);

    // Gigabytes as Task Manager counts them (1024^3), to one decimal, as this PC's tooltip does.
    static string Gigabytes(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture);

    static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
