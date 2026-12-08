using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The pairing code is typed by a person on one PC while another PC shows it, so it has to
// survive being read aloud or copied by eye (O/0, I/L/1) and still be hard to guess.
public class PairingCodeTests
{
    const string Code = "ABCDEFGHJK";
    static readonly byte[] F = [1, 2, 3];
    static readonly byte[] N = [7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7];
    static readonly DateTimeOffset T0 = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    static PairingWindow NewWindow() => new(Code, T0.AddMinutes(10));

    [Fact]
    public void A_new_code_is_ten_crockford_characters() =>
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{10}$", PairingCode.New());

    [Theory]
    [InlineData("abcde-fghjk", "ABCDEFGHJK")]
    [InlineData("ABCDE FGHJK", "ABCDEFGHJK")]
    [InlineData("o1lI0-ABCDE", "01110ABCDE")]
    public void Typed_codes_normalize(string typed, string expected) =>
        Assert.Equal(expected, PairingCode.Normalize(typed).Value);

    [Theory]
    [InlineData("")]
    [InlineData("ABCDE")]
    [InlineData("ABCDE-FGHJKX")]
    [InlineData("ABCDE-FGHJU")]
    public void Malformed_codes_do_not_normalize(string typed) =>
        Assert.True(PairingCode.Normalize(typed).HasNoValue);

    [Fact]
    public void A_code_formats_with_a_dash() =>
        Assert.Equal("ABCDE-FGHJK", PairingCode.Format("ABCDEFGHJK"));

    [Fact]
    public void A_proof_matches_only_its_own_code_and_fingerprint()
    {
        var proof = PairingProof.Client(Code, F, N);
        Assert.True(PairingProof.ClientMatches(proof, Code, F, N));
        Assert.False(PairingProof.ClientMatches(proof, Code, [9, 9, 9], N));
        Assert.False(PairingProof.ClientMatches(proof, "ABCDEFGHJM", F, N));
    }

    // The server's proof signs the nonce and every field of the grant, so nothing in it can be
    // swapped and a proof from another attempt does not carry over.
    [Fact]
    public void A_server_proof_matches_only_its_own_nonce_and_grant()
    {
        var grant = new PairGranted(Guid.NewGuid(), "BIGBOX", "2.6.200", "a2V5", "");
        var proof = PairingProof.Server(Code, F, N, grant);
        Assert.True(PairingProof.ServerMatches(proof, Code, F, N, grant));
        Assert.True(PairingProof.ServerMatches(proof, Code, F, N, grant with { ServerProof = "ignored" }));
        Assert.False(PairingProof.ServerMatches(proof, Code, F, [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1], grant));
        Assert.False(PairingProof.ServerMatches(proof, "ABCDEFGHJM", F, N, grant));
        Assert.False(PairingProof.ServerMatches(proof, Code, F, N, grant with { ClientKey = "b3RoZXI=" }));
        Assert.False(PairingProof.ServerMatches(proof, Code, F, N, grant with { ServerId = Guid.NewGuid() }));
        Assert.False(PairingProof.ServerMatches(proof, Code, F, N, grant with { Machine = "OTHER" }));
        Assert.False(PairingProof.ServerMatches(proof, Code, F, N, grant with { AppVersion = "1.0" }));
    }

    // The labels keep the two directions apart: the client's own proof is never a server proof.
    [Fact]
    public void The_client_and_server_proofs_differ_for_the_same_inputs() =>
        Assert.NotEqual(PairingProof.Client(Code, F, N), PairingProof.Server(Code, F, N, new PairGranted(Guid.Empty, "", "", "", "")));

    [Fact]
    public void The_right_proof_opens_the_window_once()
    {
        var window = NewWindow();
        Assert.True(window.Check(PairingProof.Client(Code, F, N), F, N, T0).IsSuccess);
        Assert.Equal("used", window.Check(PairingProof.Client(Code, F, N), F, N, T0).Error);
    }

    [Fact]
    public void A_proof_for_another_fingerprint_fails() =>
        Assert.Equal("code", NewWindow().Check(PairingProof.Client(Code, [9, 9, 9], N), F, N, T0).Error);

    [Fact]
    public void An_expired_window_refuses_the_right_proof() =>
        Assert.Equal("expired",
            NewWindow().Check(PairingProof.Client(Code, F, N), F, N, T0.AddMinutes(10).AddSeconds(1)).Error);

    [Fact]
    public void Five_wrong_proofs_lock_the_window()
    {
        var window = NewWindow();
        var wrong = PairingProof.Client("ZZZZZZZZZZ", F, N);
        for (var i = 0; i < 5; i++)
            Assert.Equal("code", window.Check(wrong, F, N, T0).Error);
        Assert.Equal("locked", window.Check(PairingProof.Client(Code, F, N), F, N, T0).Error);
    }
}
