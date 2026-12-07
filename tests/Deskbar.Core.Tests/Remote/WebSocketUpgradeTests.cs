using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

public class WebSocketUpgradeTests
{
    // The key is RFC 6455 section 1.3's own example; its accept value is s3pPLMBiTxaQ9kYGzzhZRbK+xOo=.
    const string Key = "dGhlIHNhbXBsZSBub25jZQ==";

    static string Head(string requestLine = "GET /deskbar-link HTTP/1.1", bool withKey = true) =>
        string.Join("\r\n",
            new[]
            {
                requestLine, "Host: 100.64.0.1:47821", "Upgrade: websocket", "Connection: Upgrade",
                withKey ? $"Sec-WebSocket-Key: {Key}" : null, "Sec-WebSocket-Version: 13"
            }.OfType<string>());

    [Fact]
    public void The_answer_carries_the_rfc_accept_value() =>
        Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n", WebSocketUpgrade.Answer(Key));

    [Fact]
    public void The_answer_is_a_full_101_head() =>
        Assert.StartsWith("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n", WebSocketUpgrade.Answer(Key));

    [Fact]
    public void A_proper_request_gives_its_key() => Assert.Equal(Key, WebSocketUpgrade.ReadKey(Head()).Value);

    [Fact]
    public void Header_names_are_case_insensitive() =>
        Assert.Equal(Key, WebSocketUpgrade.ReadKey(Head().Replace("Sec-WebSocket-Key", "sec-websocket-key")).Value);

    [Fact]
    public void A_request_for_another_path_is_refused() =>
        Assert.True(WebSocketUpgrade.ReadKey(Head("GET / HTTP/1.1")).IsFailure);

    [Fact]
    public void A_request_without_a_key_is_refused() =>
        Assert.True(WebSocketUpgrade.ReadKey(Head(withKey: false)).IsFailure);
}
