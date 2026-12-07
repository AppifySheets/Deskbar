using System.Security.Cryptography;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// The HTTP side of the WebSocket handshake (RFC 6455 section 4), done by hand on the raw TLS
// stream because the link owns its listener. Pure text in, text out, so it tests without a socket.
public static class WebSocketUpgrade
{
    // Fixed by RFC 6455 section 1.3; appended to the client's key before hashing.
    const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    // The request head (everything before the blank line, lines separated by CRLF).
    // Gives the Sec-WebSocket-Key when it is a Deskbar link upgrade, a short reason otherwise.
    public static Result<string> ReadKey(string requestHead)
    {
        var lines = (requestHead ?? "").Split("\r\n");
        // Header names are case-insensitive; a repeated header keeps its first value.
        var headers = lines.Skip(1)
            .Select(l => (Line: l, Colon: l.IndexOf(':')))
            .Where(t => t.Colon > 0)
            .Select(t => (Name: t.Line[..t.Colon].Trim(), Value: t.Line[(t.Colon + 1)..].Trim()))
            .GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);

        string Header(string name) => headers.GetValueOrDefault(name, "");

        return Result.SuccessIf(lines[0] == $"GET {LinkProtocol.Path} HTTP/1.1", "wrong request line")
            .Ensure(() => Header("Upgrade").Equals("websocket", StringComparison.OrdinalIgnoreCase), "not a websocket upgrade")
            .Ensure(() => Header("Sec-WebSocket-Version") == "13", "unsupported websocket version")
            .Ensure(() => Header("Sec-WebSocket-Key").Length > 0, "no websocket key")
            .Map(() => Header("Sec-WebSocket-Key"));
    }

    // The 101 response that completes the handshake, ending in the blank line.
    public static string Answer(string key) =>
        "HTTP/1.1 101 Switching Protocols\r\n" +
        "Upgrade: websocket\r\n" +
        "Connection: Upgrade\r\n" +
        $"Sec-WebSocket-Accept: {Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptGuid)))}\r\n" +
        "\r\n";
}
