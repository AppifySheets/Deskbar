using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// The one-time code that pairs a client PC with a server PC. The server shows it, the person
// types it on the client. It is Crockford base32 (no I, L, O, U) so it survives being read
// aloud or copied by eye, and shown as XXXXX-XXXXX.
public static class PairingCode
{
    // Crockford base32 alphabet: digits then letters without I, L, O, U.
    const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    const int Length = 10;

    // 10 characters x 5 bits = 50 bits, drawn from the OS generator, never System.Random.
    public static string New() =>
        string.Create(Length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        });

    // What the person typed, forgiven: case, spaces and dashes are dropped, and the look-alikes
    // Crockford defines are mapped (O to 0, I and L to 1). None unless exactly 10 valid characters remain.
    public static Maybe<string> Normalize(string typed)
    {
        var cleaned = new string((typed ?? "")
            .Where(c => c is not (' ' or '-'))
            .Select(c => char.ToUpperInvariant(c) switch { 'O' => '0', 'I' or 'L' => '1', var u => u })
            .ToArray());
        return cleaned.Length == Length && cleaned.All(c => Alphabet.Contains(c))
            ? Maybe.From(cleaned)
            : Maybe<string>.None;
    }

    // XXXXX-XXXXX, for showing on screen.
    public static string Format(string normalized) => $"{normalized[..5]}-{normalized[5..]}";
}

// Pairing is proved in BOTH directions with the code, and the code itself never crosses the wire.
// The key of every proof is the normalized code (UTF-8); what differs is the data it signs.
//
// The client proves it knows the code:
//   Client = HMAC-SHA256(code, "client" | fingerprint | nonce)
// fingerprint is the certificate the client saw, nonce 16 random bytes the client drew for this
// one attempt. A man in the middle shows its own certificate, so a proof made for its fingerprint
// fails against the real server's, and it cannot make a right one without the code.
//
// The server proves it knows the code too, before the client stores anything:
//   Server = HMAC-SHA256(code, "server" | fingerprint | nonce | ServerId | Machine | AppVersion | ClientKey)
// Without this half, pairing authenticated only the client: whoever answered the dial (a spoofed
// address on the LAN, a mistyped address, a hostile peer on the same tailnet) could reply
// PairGranted without knowing the code and get its own certificate pinned as "the server". Now
// only a machine that was shown the code can produce a grant the client accepts.
//   - The "client"/"server" labels keep the two proofs apart, so the client's proof can never be
//     reflected back as a server proof.
//   - The client's fresh nonce makes every server proof good for one attempt only: a proof
//     recorded from an earlier pairing does not verify against a new nonce.
//   - Every field of the grant is signed, so none can be swapped in transit (above all ClientKey,
//     which the client keeps and sends back on every Hello).
// Each part is written as a 4-byte big-endian length and then its bytes, so two different lists
// of parts can never run together into the same bytes (the grant's strings vary in length).
public static class PairingProof
{
    static readonly byte[] ClientLabel = "client"u8.ToArray();
    static readonly byte[] ServerLabel = "server"u8.ToArray();

    public static byte[] Client(string normalizedCode, byte[] fingerprint, byte[] nonce) =>
        Sign(normalizedCode, ClientLabel, fingerprint, nonce);

    // ServerProof of the grant is not signed (it is the signature); every other field is.
    public static byte[] Server(string normalizedCode, byte[] fingerprint, byte[] nonce, PairGranted grant) =>
        Sign(normalizedCode, ServerLabel, fingerprint, nonce, grant.ServerId.ToByteArray(),
            Encoding.UTF8.GetBytes(grant.Machine), Encoding.UTF8.GetBytes(grant.AppVersion), Encoding.UTF8.GetBytes(grant.ClientKey));

    // Both checks are fixed-time, so the comparison does not leak how many leading bytes were right.
    public static bool ClientMatches(byte[] proof, string normalizedCode, byte[] fingerprint, byte[] nonce) =>
        CryptographicOperations.FixedTimeEquals(proof, Client(normalizedCode, fingerprint, nonce));

    public static bool ServerMatches(byte[] proof, string normalizedCode, byte[] fingerprint, byte[] nonce, PairGranted grant) =>
        CryptographicOperations.FixedTimeEquals(proof, Server(normalizedCode, fingerprint, nonce, grant));

    static byte[] Sign(string normalizedCode, params byte[][] parts) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode), parts.SelectMany(p => LengthOf(p).Concat(p)).ToArray());

    static byte[] LengthOf(byte[] part)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
        return length;
    }
}

// One pairing attempt window on the server: valid until a time, opened by one right proof,
// locked after five wrong ones. Check is serialized because connections arrive concurrently.
public sealed class PairingWindow(string code, DateTimeOffset until)
{
    const int MaxWrongTries = 5;

    readonly object gate = new();
    bool used;
    int wrongTries;

    // Failure texts are part of the contract: "expired", "locked", "code", "used".
    public Result Check(byte[] proof, byte[] fingerprint, byte[] nonce, DateTimeOffset now)
    {
        lock (gate)
        {
            // Once opened the window stays opened: "used" wins over everything.
            if (used) return Result.Failure("used");
            if (now > until) return Result.Failure("expired");
            // Five wrong tries lock it; the sixth call is refused whatever it carries.
            if (wrongTries >= MaxWrongTries) return Result.Failure("locked");
            if (!PairingProof.ClientMatches(proof, code, fingerprint, nonce))
            {
                wrongTries++;
                return Result.Failure("code");
            }
            used = true;
            return Result.Success();
        }
    }

    // The server's half of the pairing proof for a grant (see PairingProof). The window is the one
    // place on the server that holds the code, so the proof is made here. Only called after Check
    // succeeded: a grant goes out only to a client that proved the code first.
    public byte[] ServerProof(byte[] fingerprint, byte[] nonce, PairGranted grant) =>
        PairingProof.Server(code, fingerprint, nonce, grant);
}
