using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The server's certificate is made once and reloaded from PFX bytes on every start. SChannel
// (Windows TLS) refuses a certificate whose private key is ephemeral, so Load must hand back a
// real key every time, and the fingerprint the client pins must not change between loads.
public class LinkCertificateTests
{
    [Fact]
    public void A_reloaded_certificate_keeps_its_fingerprint_and_key()
    {
        var pfx = LinkCertificate.NewPfx();
        using var first = LinkCertificate.Load(pfx);
        using var second = LinkCertificate.Load(pfx);

        Assert.Equal(LinkCertificate.Fingerprint(first), LinkCertificate.Fingerprint(second));
        Assert.True(first.HasPrivateKey);
        Assert.True(second.HasPrivateKey);
    }

    [Fact]
    public void The_certificate_is_named_and_valid_for_years()
    {
        using var cert = LinkCertificate.Load(LinkCertificate.NewPfx());

        Assert.Equal("CN=Deskbar link", cert.Subject);
        Assert.True(cert.NotAfter > DateTime.Now.AddYears(19));
        Assert.True(cert.NotBefore < DateTime.Now);
    }

    [Fact]
    public void The_fingerprint_shows_as_colon_hex() =>
        Assert.Equal("01:AB:FF", LinkCertificate.Show([0x01, 0xAB, 0xFF]));
}
