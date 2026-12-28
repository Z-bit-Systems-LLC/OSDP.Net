using System;
using NUnit.Framework;
using OSDP.Net.Pairing;

namespace OSDP.Net.Tests.Pairing;

[TestFixture]
[Category("Unit")]
public class PairingTrustAnchorTest
{
    private static readonly DeviceIdentity Identity = new("ACME Access", "AR-200", "SN-0001");

    [Test]
    public void CaAnchor_AcceptsCertificateFromSameCa()
    {
        var ca = CertificateAuthority.Demo();
        var credentials = PairingCredentials.Generate(Identity, ca);
        var anchor = PairingTrustAnchor.FromCa(ca);

        Assert.That(anchor.Validate(credentials.Certificate), Is.True);
    }

    [Test]
    public void CaAnchor_RejectsCertificateFromDifferentCa()
    {
        var issuingCa = CertificateAuthority.Demo();
        var credentials = PairingCredentials.Generate(Identity, issuingCa);
        var otherAnchor = PairingTrustAnchor.FromCa(CertificateAuthority.Create("OTHER-CA"));

        Assert.That(otherAnchor.Validate(credentials.Certificate), Is.False);
    }

    [Test]
    public void CaCertificateAnchor_RejectsSameKeyUnderDifferentIssuerName()
    {
        var renamedCa = CertificateAuthority.FromSeed(CertificateAuthority.DemoSeed, "RENAMED-CA");
        var certificate = PairingCredentials.Generate(Identity, renamedCa).Certificate;
        var demoCa = CertificateAuthority.Demo();

        Assert.Multiple(() =>
        {
            Assert.That(PairingTrustAnchor.FromCaCertificate(demoCa.EncodeCertificate()).Validate(certificate),
                Is.False);
            Assert.That(PairingTrustAnchor.FromCaPublicKey(demoCa.PublicKey).Validate(certificate), Is.True);
        });
    }

    [Test]
    public void CaCertificateAnchor_RejectsForgedIssuerName()
    {
        var impostor = CertificateAuthority.Create(CertificateAuthority.DemoName);
        var certificate = PairingCredentials.Generate(Identity, impostor).Certificate;

        Assert.That(PairingTrustAnchor.FromCa(CertificateAuthority.Demo()).Validate(certificate), Is.False);
    }

    [Test]
    public void FromCaCertificate_DeviceCertificate_Throws()
    {
        var certificate = PairingCredentials.GenerateSelfSigned(Identity).Certificate;

        Assert.Throws<FormatException>(() => PairingTrustAnchor.FromCaCertificate(certificate.Encode()));
    }

    [Test]
    public void CaAnchor_EnforcesValidityWindowWhenNowProvided()
    {
        var ca = CertificateAuthority.Demo();
        var credentials = PairingCredentials.Generate(Identity, ca);
        var anchor = PairingTrustAnchor.FromCa(ca);

        Assert.Multiple(() =>
        {
            Assert.That(anchor.Validate(credentials.Certificate, DateTimeOffset.UtcNow), Is.True);
            Assert.That(anchor.Validate(credentials.Certificate,
                DateTimeOffset.UtcNow + TimeSpan.FromDays(4000)), Is.False, "Expired certificate must be rejected");
        });
    }

    [Test]
    public void PinnedAnchor_AcceptsPinnedSelfSignedCertificate()
    {
        var credentials = PairingCredentials.GenerateSelfSigned(Identity);
        var anchor = PairingTrustAnchor.FromPinnedThumbprints(new[] { credentials.Certificate.Thumbprint });

        Assert.That(anchor.Validate(credentials.Certificate), Is.True);
    }

    [Test]
    public void PinnedAnchor_RejectsUnpinnedCertificate()
    {
        var pinned = PairingCredentials.GenerateSelfSigned(Identity);
        var other = PairingCredentials.GenerateSelfSigned(new DeviceIdentity("X", "Y", "Z"));
        var anchor = PairingTrustAnchor.FromPinnedThumbprints(new[] { pinned.Certificate.Thumbprint });

        Assert.That(anchor.Validate(other.Certificate), Is.False);
    }

    [Test]
    public void PinnedAnchor_RejectsPinnedThumbprintWithBrokenSelfSignature()
    {
        // A CA-issued certificate is not self-signed, so a pinned anchor must reject it even if
        // its thumbprint is pinned (VerifySelfSignature fails).
        var ca = CertificateAuthority.Demo();
        var credentials = PairingCredentials.Generate(Identity, ca);
        var anchor = PairingTrustAnchor.FromPinnedThumbprints(new[] { credentials.Certificate.Thumbprint });

        Assert.That(anchor.Validate(credentials.Certificate), Is.False);
    }

    [Test]
    public void UnverifiedACUAnchor_AcceptsCertificateFromAnyIssuer()
    {
        var anchor = PairingTrustAnchor.ForUnverifiedACU();
        var issued = PairingCredentials.Generate(Identity, CertificateAuthority.Create("ANY-CA")).Certificate;
        var selfSigned = PairingCredentials.GenerateSelfSigned(Identity).Certificate;

        Assert.Multiple(() =>
        {
            Assert.That(anchor.AcceptsUnverifiedACU, Is.True);
            Assert.That(anchor.IsCaAnchor, Is.False);
            Assert.That(anchor.Validate(issued), Is.True);
            Assert.That(anchor.Validate(selfSigned), Is.True);
            Assert.That(anchor.Validate(null), Is.False);
            Assert.That(anchor.Validate(selfSigned, DateTimeOffset.UtcNow + TimeSpan.FromDays(4000)), Is.False,
                "The validity period is still enforced on request");
        });
    }

    [Test]
    public void OtherAnchors_DoNotAcceptUnverifiedACU()
    {
        var ca = CertificateAuthority.Demo();
        var thumbprint = PairingCredentials.GenerateSelfSigned(Identity).Certificate.Thumbprint;

        Assert.Multiple(() =>
        {
            Assert.That(PairingTrustAnchor.FromCa(ca).AcceptsUnverifiedACU, Is.False);
            Assert.That(PairingTrustAnchor.FromCaPublicKey(ca.PublicKey).AcceptsUnverifiedACU, Is.False);
            Assert.That(PairingTrustAnchor.FromPinnedThumbprints(new[] { thumbprint }).AcceptsUnverifiedACU,
                Is.False);
        });
    }

    [Test]
    public void Validate_NullCertificate_ReturnsFalse()
    {
        var anchor = PairingTrustAnchor.FromCa(CertificateAuthority.Demo());
        Assert.That(anchor.Validate(null), Is.False);
    }
}
