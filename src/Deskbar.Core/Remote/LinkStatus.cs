using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// Where the link stands, for the one line Manage shows.
public enum LinkState { Off, NotPaired, Listening, Connecting, Connected, Refused, Problem }

public sealed record LinkStatus(
    LinkState State,
    string? Endpoint = null,
    string? PeerMachine = null,
    string? PeerVersion = null,
    DateTimeOffset? LastSeen = null,
    string? Problem = null)
{
    // The LinkFeatures the connected peer listed in its Hello or Welcome. Empty when not connected.
    public ValueList<string> PeerFeatures { get; init; } = [];

    // The connected server's machine id, from its Welcome (client side only; null otherwise). A session started there is
    // marked with it (TaskSession.Host, remote sessions step 3).
    public Guid? PeerId { get; init; }

    // What the connected server said about its machine in its Welcome (HostInfo, server-first placement PR 2). Client side
    // only, and null from a server that predates it (read as Windows) or while not connected. The host keeps the last one
    // per server across a dropped link (ServerLink.Host).
    public HostInfo? PeerHost { get; init; }
}

// The link's clocks in one place so tests can run them fast. Order: heartbeat every, silence before the
// peer is dropped (three missed heartbeats), first redial wait, redial ceiling, how long a pairing code lives.
public sealed record LinkTimings(TimeSpan HeartbeatEvery, TimeSpan SilenceLimit, TimeSpan RetryFirst, TimeSpan RetryMax, TimeSpan PairingLife)
{
    public static readonly LinkTimings Default = new(
        TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10));
}

// The fixed wording for each state. Copy is part of the spec; change it there first.
public static class LinkStatusText
{
    public static string Describe(LinkStatus s, DateTimeOffset now) => s.State switch
    {
        LinkState.Off => "Off",
        LinkState.NotPaired => "Not paired with a server.",
        LinkState.Listening when s.PeerMachine is null => $"Listening on {s.Endpoint}. No PC paired yet.",
        LinkState.Listening when s.LastSeen is null => $"Listening on {s.Endpoint}. {s.PeerMachine} has not connected yet.",
        LinkState.Listening => $"Listening on {s.Endpoint}. {s.PeerMachine} last seen {Ago(s.LastSeen.Value, now)}.",
        LinkState.Connecting when s.Problem is null => $"Connecting to {s.Endpoint}…",
        LinkState.Connecting => $"Connecting to {s.Endpoint}. Last try: {s.Problem}",
        LinkState.Connected => $"Connected to {s.PeerMachine}, Deskbar {s.PeerVersion}. Last heard {(s.LastSeen is { } seen ? Ago(seen, now) : "just now")}.",
        LinkState.Refused => $"Refused: {s.Problem}",
        _ => s.Problem ?? "",
    };

    // Floor division, so 119 s is "1 min ago". A time in the future (clock skew) reads "just now".
    public static string Ago(DateTimeOffset then, DateTimeOffset now) => (now - then) switch
    {
        var d when d < TimeSpan.FromMinutes(1) => "just now",
        var d when d < TimeSpan.FromHours(1) => $"{(int)d.TotalMinutes} min ago",
        var d when d < TimeSpan.FromHours(48) => $"{(int)d.TotalHours} h ago",
        var d => $"{(int)d.TotalDays} d ago",
    };
}
