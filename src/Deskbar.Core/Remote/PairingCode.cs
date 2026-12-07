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

// The pairing message proves the client knows the code without sending it:
// HMAC-SHA256(key: normalized code, data: the certificate fingerprint the client saw).
// A man in the middle presents a different certificate, so a proof made for its fingerprint
// fails against the real server's.
public static class PairingProof
{
    public static byte[] Of(string normalizedCode, byte[] fingerprint) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode), fingerprint);

    // Fixed-time, so the comparison does not leak how many leading bytes were right.
    public static bool Matches(byte[] proof, string normalizedCode, byte[] fingerprint) =>
        CryptographicOperations.FixedTimeEquals(proof, Of(normalizedCode, fingerprint));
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
    public Result Check(byte[] proof, byte[] fingerprint, DateTimeOffset now)
    {
        lock (gate)
        {
            // Once opened the window stays opened: "used" wins over everything.
            if (used) return Result.Failure("used");
            if (now > until) return Result.Failure("expired");
            // Five wrong tries lock it; the sixth call is refused whatever it carries.
            if (wrongTries >= MaxWrongTries) return Result.Failure("locked");
            if (!PairingProof.Matches(proof, code, fingerprint))
            {
                wrongTries++;
                return Result.Failure("code");
            }
            used = true;
            return Result.Success();
        }
    }
}
