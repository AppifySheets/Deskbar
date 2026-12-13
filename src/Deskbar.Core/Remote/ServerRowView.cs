using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// ONE ROW OF THE SERVERS CARD in Manage's Servers tab (server-first placement PR 4, layout B of the mockup
// .claude-mockups/manage-servers/index.html, and its section 2, "A server row in each state"). The window draws a grid:
//
//   dot | Machine (bold) over its state line | OS and labels as chips | Load | Sessions | Pair again? Unpair
//
// Every decision about a row is made here, from the server's link and its last load report, so a unit test pins each
// state without a window:
//   Connected      green dot, "Connected, last heard just now", the cpu|mem|disk readings, "3 / 6 working".
//   Busy or full   still green (the link is fine), the readings ringed amber, "Busy: starts go to the next server, or
//                  wait", and "6 / 6, full" when it runs its cap.
//   Connecting     amber dot, "Connecting, last try timed out", "no reading yet" (or when it was last seen), "not yet".
//   Refused        red dot, "Refused: <why>", the one state with Pair again, which opens the Add a server form filled in
//                  with its address, since pairing again replaces the dead pairing.
// The readings are the same three levels as the bar's server button (ServerLoadViews.Of): shown only while current, that
// is connected with a report younger than ServerLoadViews.Stale.
public enum ServerDot { Ok, Wait, Bad }

/// <summary>Three levels in percent, 0..100, as the bar's server button draws them.</summary>
public sealed record LoadLevels(double Cpu, double Memory, double Disk);

/// <summary>One server's row (see the header).</summary>
/// <param name="Readings">The levels while current; none draws <paramref name="NoReading"/> in the Load column instead.</param>
/// <param name="Busy">The server's own busy verdict is set, or it runs its cap: the readings get an amber ring.</param>
/// <param name="Endpoint">Where it is dialled, for Pair again's form.</param>
public sealed record ServerRowView(
    Guid Id,
    string Machine,
    ServerDot Dot,
    string State,
    string Os,
    ValueList<string> Labels,
    Maybe<LoadLevels> Readings,
    string NoReading,
    string Sessions,
    bool Busy,
    bool PairAgain,
    string Endpoint);

public static class ServerRowViews
{
    /// <summary>The row for one paired server, at <paramref name="now"/> (for "last heard" and the report's age).</summary>
    public static ServerRowView Of(ServerLink server, DateTimeOffset now)
    {
        var status = server.Status;
        var connected = status.State == LinkState.Connected;
        var load = server.Load;
        // Current: connected, and the report arrived here within Stale, as the bar's button reads it.
        var current = connected && load.HasValue && server.LoadAt is { } at && now - at <= ServerLoadViews.Stale;
        var full = current && load.Value.Cap > 0 && load.Value.ClaudeWorking >= load.Value.Cap;
        var busy = current && (load.Value.Busy is not null || full);
        var lastSeen = server.LastSeen ?? status.LastSeen;

        var state = status.State switch
        {
            LinkState.Connected when busy => "Busy: starts go to the next server, or wait",
            LinkState.Connected => $"Connected, last heard {(status.LastSeen is { } seen ? LinkStatusText.Ago(seen, now) : "just now")}",
            LinkState.Connecting when status.Problem is { Length: > 0 } problem => $"Connecting, last try {Lower(problem)}",
            LinkState.Connecting => "Connecting",
            LinkState.Refused => $"Refused: {status.Problem ?? "the server turned this PC down"}",
            _ => status.Problem ?? "Not connected",
        };
        var dot = status.State switch
        {
            LinkState.Connected => ServerDot.Ok,
            LinkState.Connecting => ServerDot.Wait,
            _ => ServerDot.Bad,
        };
        var noReading = !connected && lastSeen is { } last ? $"last seen {LinkStatusText.Ago(last, now)}" : "no reading yet";
        var sessions = current
            ? full ? Inv($"{load.Value.ClaudeWorking} / {load.Value.Cap}, full") : Inv($"{load.Value.ClaudeWorking} / {load.Value.Cap} working")
            : "not yet";

        return new ServerRowView(
            server.Id,
            SessionPlacement.NameOf(server),
            dot,
            state,
            server.Host.Map(h => h.Os).GetValueOrDefault(HostOs.Windows),
            server.Host.Map(h => h.Labels).GetValueOrDefault([]),
            current ? new LoadLevels(Percent(load.Value.Cpu), Percent(MemoryPercent(load.Value)), Percent(load.Value.Disk)) : Maybe<LoadLevels>.None,
            noReading,
            sessions,
            busy,
            status.State == LinkState.Refused,
            status.Endpoint ?? "");
    }

    /// <summary>"cpu 34 | mem 61 | disk 48", the readings beside the three bars.</summary>
    public static string Text(LoadLevels levels) => Inv($"cpu {levels.Cpu:0} | mem {levels.Memory:0} | disk {levels.Disk:0}");

    // "Timed out." reads "timed out" after "last try".
    static string Lower(string text) =>
        (text.Length > 1 && char.IsUpper(text[0]) && !char.IsUpper(text[1]) ? char.ToLowerInvariant(text[0]) + text[1..] : text).TrimEnd('.');

    static double MemoryPercent(HostLoad load) => load.MemoryTotal <= 0 ? 0 : 100.0 * load.MemoryUsed / load.MemoryTotal;

    static double Percent(double value) => Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100);

    static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

// THE OVERFLOW CARD'S WORDS (server-first placement PR 4, layout B): each line reads "Same as the busy hold (90%)" or
// "Same as the cap (10)" while unset, since unset means this PC's ordinary gate (AppState.Overflow), and the number and
// "default 85%, the busy hold" once set stricter. "This PC now" ends with whether a start under auto could overflow here
// now, in SessionPlacement.WhyNotHere's words.
public static class OverflowTexts
{
    public static string SameAsBusyHold(int percent) => Inv($"Same as the busy hold ({percent}%)");

    public static string SameAsCap(int sessions) => Inv($"Same as the cap ({sessions})");

    public static string DefaultBusyHold(int percent) => Inv($"default {percent}%, the busy hold");

    public static string DefaultCap(int sessions) => Inv($"default {sessions}, the cap");

    /// <summary>The card's subtitle under its title: what off means, or that it is on.</summary>
    public static string Subtitle(bool on) =>
        on ? "On: a start no server can take runs here while this PC is under the lines below."
           : "Off: a start waits for a server.";

    /// <summary>"2 running, under the line", or why a start would not overflow here now.</summary>
    public static string ThisPcNow(ThisPcLoad load, OverflowSettings overflow) =>
        SessionPlacement.WhyNotHere(load, overflow).Match(
            why => Inv($"{load.SessionsInTurn} running; {why}"),
            () => Inv($"{load.SessionsInTurn} running, under the line"));

    static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
