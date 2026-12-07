using System.Net;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The client types where the server is; the server offers only private interfaces to listen on.
public class LinkEndpointTests
{
    static IPAddress Ip(string text) => IPAddress.Parse(text);

    [Theory]
    [InlineData("100.101.1.2", "100.101.1.2", 47821)]
    [InlineData("server:5000", "server", 5000)]
    [InlineData("[fd7a:115c:a1e0::1]:5000", "fd7a:115c:a1e0::1", 5000)]
    [InlineData("fd7a:115c:a1e0::1", "fd7a:115c:a1e0::1", 47821)]
    [InlineData("  server:5000 ", "server", 5000)]
    public void Endpoints_parse(string text, string host, int port) =>
        Assert.Equal(new LinkEndpoint(host, port), LinkEndpoint.Parse(text).Value);

    [Theory]
    [InlineData("")]
    [InlineData("server:0")]
    [InlineData("server:70000")]
    [InlineData("server:x")]
    // A host a URI cannot hold: the client would otherwise throw building wss://host:port.
    [InlineData("my pc")]
    [InlineData("my pc:47821")]
    [InlineData("my%pc")]
    [InlineData("server/x")]
    // The port is plain digits only: no sign, no spaces, no thousands separator.
    [InlineData("server:+80")]
    [InlineData("server: 80")]
    [InlineData("server:4,000")]
    public void Bad_endpoints_fail(string text) => Assert.True(LinkEndpoint.Parse(text).IsFailure);

    [Fact]
    public void An_ipv6_endpoint_is_shown_in_brackets()
    {
        Assert.Equal("[fd7a:115c:a1e0::1]:5000", new LinkEndpoint("fd7a:115c:a1e0::1", 5000).ToString());
        Assert.Equal("server:5000", new LinkEndpoint("server", 5000).ToString());
    }

    [Fact]
    public void Tailscale_wins_the_default()
    {
        var candidates = ListenAddresses.Candidates([("lan", Ip("192.168.1.5")), ("ts", Ip("100.88.1.2"))]);
        Assert.Equal(Ip("100.88.1.2"), ListenAddresses.Default(candidates).Value);
    }

    [Fact]
    public void Without_tailscale_the_lan_is_the_default() =>
        Assert.Equal(Ip("192.168.1.5"), ListenAddresses.Default(ListenAddresses.Candidates([("lan", Ip("192.168.1.5"))])).Value);

    [Fact]
    public void Loopback_public_and_link_local_are_never_candidates() =>
        Assert.Equal([Ip("10.0.0.2")], ListenAddresses.Candidates([
            ("lo", Ip("127.0.0.1")), ("wan", Ip("8.8.8.8")), ("apipa", Ip("169.254.3.4")), ("lan", Ip("10.0.0.2"))]));

    [Fact]
    public void Candidates_keep_order_and_drop_duplicates_and_mapped_forms() =>
        Assert.Equal([Ip("172.16.0.1"), Ip("100.64.0.9"), Ip("fd7a:115c:a1e0::5")], ListenAddresses.Candidates([
            ("a", Ip("172.16.0.1")), ("b", Ip("::ffff:172.16.0.1")), ("c", Ip("100.64.0.9")),
            ("d", Ip("fd7a:115c:a1e0::5")), ("e", Ip("fd12::1")), ("f", Ip("100.128.0.1"))]));

    [Fact]
    public void The_tailscale_ipv6_beats_a_lan_when_no_tailscale_ipv4() =>
        Assert.Equal(Ip("fd7a:115c:a1e0::5"), ListenAddresses.Default([Ip("192.168.1.5"), Ip("fd7a:115c:a1e0::5")]).Value);

    [Fact]
    public void No_candidates_means_no_default() =>
        Assert.True(ListenAddresses.Default([]).HasNoValue);
}
