using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The pairing code is typed by a person on one PC while another PC shows it, so it has to
// survive being read aloud or copied by eye (O/0, I/L/1) and still be hard to guess.
public class PairingCodeTests
{
    const string Code = "ABCDEFGHJK";
    static readonly byte[] F = [1, 2, 3];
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
        var proof = PairingProof.Of(Code, F);
        Assert.True(PairingProof.Matches(proof, Code, F));
        Assert.False(PairingProof.Matches(proof, Code, [9, 9, 9]));
        Assert.False(PairingProof.Matches(proof, "ABCDEFGHJM", F));
    }

    [Fact]
    public void The_right_proof_opens_the_window_once()
    {
        var window = NewWindow();
        Assert.True(window.Check(PairingProof.Of(Code, F), F, T0).IsSuccess);
        Assert.Equal("used", window.Check(PairingProof.Of(Code, F), F, T0).Error);
    }

    [Fact]
    public void A_proof_for_another_fingerprint_fails() =>
        Assert.Equal("code", NewWindow().Check(PairingProof.Of(Code, [9, 9, 9]), F, T0).Error);

    [Fact]
    public void An_expired_window_refuses_the_right_proof() =>
        Assert.Equal("expired",
            NewWindow().Check(PairingProof.Of(Code, F), F, T0.AddMinutes(10).AddSeconds(1)).Error);

    [Fact]
    public void Five_wrong_proofs_lock_the_window()
    {
        var window = NewWindow();
        var wrong = PairingProof.Of("ZZZZZZZZZZ", F);
        for (var i = 0; i < 5; i++)
            Assert.Equal("code", window.Check(wrong, F, T0).Error);
        Assert.Equal("locked", window.Check(PairingProof.Of(Code, F), F, T0).Error);
    }
}
