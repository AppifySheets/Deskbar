using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// Where a client dials: a host (name or address) and a port, as a person types it.
public sealed record LinkEndpoint(string Host, int Port)
{
    public const int DefaultPort = 47821;

    // Accepts host, host:port, a.b.c.d:port, [ipv6]:port and a bare IPv6 address. Whitespace around
    // the text is ignored. A host with more than one ':' and no brackets cannot carry a port (it is
    // ambiguous), so it is read as a bare IPv6 address on the default port.
    public static Result<LinkEndpoint> Parse(string text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0)
            return Result.Failure<LinkEndpoint>("Type the other PC's address.");

        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close < 0)
                return Result.Failure<LinkEndpoint>("The address has a '[' with no closing ']'.");
            var rest = s[(close + 1)..];
            return rest.Length == 0 ? WithPort(s[1..close], DefaultPort.ToString())
                : rest.StartsWith(':') ? WithPort(s[1..close], rest[1..])
                : Result.Failure<LinkEndpoint>("After ']' only ':port' may follow.");
        }

        return s.Count(c => c == ':') switch
        {
            0 => WithPort(s, DefaultPort.ToString()),
            1 => WithPort(s[..s.IndexOf(':')], s[(s.IndexOf(':') + 1)..]),
            _ => IPAddress.TryParse(s, out _)
                ? WithPort(s, DefaultPort.ToString())
                : Result.Failure<LinkEndpoint>("That is not a valid IPv6 address."),
        };
    }

    // The host must be something a URI can carry as its host (a DNS name, IPv4 or IPv6), because the
    // client dials wss://host:port; "my pc" or "my%pc" would only fail later, inside the dial. The
    // port is plain ASCII digits (NumberStyles.None, invariant): no sign, spaces or separators.
    static Result<LinkEndpoint> WithPort(string host, string port) =>
        host.Length == 0 ? Result.Failure<LinkEndpoint>("The address has no host.")
        : Uri.CheckHostName(host) == UriHostNameType.Unknown ? Result.Failure<LinkEndpoint>("That is not a valid host name or address.")
        : !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535
            ? Result.Failure<LinkEndpoint>("The port must be a number from 1 to 65535.")
        : Result.Success(new LinkEndpoint(host, p));

    // IPv6 goes back into brackets so the port stays unambiguous.
    public override string ToString() => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
}

// Which addresses the server may listen on. The link is only ever offered on private interfaces
// (never 0.0.0.0 or ::), and Tailscale's address is preferred because it works across networks.
public static class ListenAddresses
{
    // Keeps private and Tailscale addresses in the order given, drops everything else (loopback,
    // link-local, public) and duplicates. An IPv4-mapped IPv6 address counts as its IPv4 form.
    public static IReadOnlyList<IPAddress> Candidates(IEnumerable<(string Interface, IPAddress Address)> found) =>
        found.Select(f => f.Address.IsIPv4MappedToIPv6 ? f.Address.MapToIPv4() : f.Address)
            .Where(a => IsTailscaleV4(a) || IsTailscaleV6(a) || IsPrivateV4(a))
            .Distinct()
            .ToList();

    // Whether an address is one of Tailscale's (IPv4 100.64.0.0/10 or IPv6 fd7a:115c:a1e0::/48). The host rebinds a server
    // that has no chosen address from a LAN address to one of these when Tailscale comes up after it.
    public static bool IsTailscale(IPAddress a) => IsTailscaleV4(a) || IsTailscaleV6(a);

    // Tailscale IPv4, else Tailscale IPv6, else the first private IPv4.
    public static Maybe<IPAddress> Default(IReadOnlyList<IPAddress> candidates) =>
        Maybe.From(candidates.FirstOrDefault(IsTailscaleV4)
            ?? candidates.FirstOrDefault(IsTailscaleV6)
            ?? candidates.FirstOrDefault(IsPrivateV4));

    // Unicast addresses of every interface that is up, with the interface's name.
    public static IEnumerable<(string, IPAddress)> OnThisMachine() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(u => (n.Name, u.Address)));

    static bool IsV4(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork;

    // 100.64.0.0/10, the carrier-grade NAT range Tailscale hands out.
    static bool IsTailscaleV4(IPAddress a) =>
        IsV4(a) && a.GetAddressBytes() is [100, var b, ..] && (b & 0xC0) == 0x40;

    // fd7a:115c:a1e0::/48, Tailscale's IPv6 range.
    static bool IsTailscaleV6(IPAddress a) =>
        a.AddressFamily == AddressFamily.InterNetworkV6
        && a.GetAddressBytes() is [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0, ..];

    // 10/8, 172.16/12, 192.168/16.
    static bool IsPrivateV4(IPAddress a) =>
        IsV4(a) && a.GetAddressBytes() is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..];
}
