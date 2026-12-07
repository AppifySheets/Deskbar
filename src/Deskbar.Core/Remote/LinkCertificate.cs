using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Deskbar.Core.Remote;

// The server PC's TLS certificate for the link. It is self-signed on purpose: the client does not
// ask a certificate authority, it pins the fingerprint it was shown at pairing. So the only things
// that matter are that the key is strong, the certificate outlives any reasonable pairing (20
// years), and the same bytes load to the same fingerprint every time.
public static class LinkCertificate
{
    const string Subject = "CN=Deskbar link";

    // Server authentication, the enhanced key usage TLS clients and servers look for.
    const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    // A fresh ECDSA P-256 certificate, exported as a PFX with no password. The caller protects the
    // bytes (DPAPI on disk); a password here would only be one more secret stored beside them.
    public static byte[] NewPfx()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(ServerAuthOid)], critical: false));

        // NotBefore a day early so a client PC whose clock is slightly behind still accepts it.
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
        return cert.Export(X509ContentType.Pfx);
    }

    // Loads from PFX bytes with the default key storage, NOT EphemeralKeySet: SChannel, the TLS
    // stack under SslStream on Windows, cannot use a certificate whose private key is ephemeral.
    // A certificate straight out of CreateSelfSigned is ephemeral, which is why NewPfx exports and
    // this reloads instead of handing the created certificate back.
    public static X509Certificate2 Load(byte[] pfx) =>
        X509CertificateLoader.LoadPkcs12(pfx, password: null);

    // SHA-256 of the certificate's DER bytes: what the client pins and what the pairing proof signs.
    public static byte[] Fingerprint(X509Certificate cert) =>
        SHA256.HashData(cert.GetRawCertData());

    // For people to compare by eye on both screens: uppercase hex pairs joined by colons.
    public static string Show(byte[] fingerprint) =>
        string.Join(':', fingerprint.Select(b => b.ToString("X2")));
}
