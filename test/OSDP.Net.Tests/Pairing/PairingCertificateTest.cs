using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NUnit.Framework;
using OSDP.Net.Pairing;

namespace OSDP.Net.Tests.Pairing;

[TestFixture]
[Category("Unit")]
public class PairingCertificateTest
{
    private static readonly DeviceIdentity Identity = new("ACME Access", "AR-200", "SN-0001");
    private static readonly DateTimeOffset NotBefore = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    private static readonly DateTimeOffset NotAfter = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);

    private static CertificateAuthority Ca() => CertificateAuthority.Demo();

    private static PairingCertificate IssueDemoCert(CertificateAuthority ca)
    {
        var deviceKey = PairingCryptoProvider.GenerateMLDsaKeyPair(FixedSeed(0x11));
        return ca.IssueCertificate(Identity, deviceKey.PublicKey, NotBefore, NotAfter, FixedSerial());
    }

    [Test]
    public void EncodeDecode_RoundTripsAllFields()
    {
        var ca = Ca();
        var certificate = IssueDemoCert(ca);

        var decoded = PairingCertificate.Decode(certificate.Encode());

        Assert.Multiple(() =>
        {
            Assert.That(decoded.SerialNumber, Is.EqualTo(certificate.SerialNumber));
            Assert.That(decoded.Issuer, Is.EqualTo("CN=" + CertificateAuthority.DemoName));
            Assert.That(decoded.NotBefore, Is.EqualTo(NotBefore));
            Assert.That(decoded.NotAfter, Is.EqualTo(NotAfter));
            Assert.That(decoded.Subject.Manufacturer, Is.EqualTo(Identity.Manufacturer));
            Assert.That(decoded.Subject.Model, Is.EqualTo(Identity.Model));
            Assert.That(decoded.Subject.SerialNumber, Is.EqualTo(Identity.SerialNumber));
            Assert.That(decoded.PublicKey, Is.EqualTo(certificate.PublicKey));
            Assert.That(decoded.Signature, Is.EqualTo(certificate.Signature));
        });
    }

    [Test]
    public void Encode_IsDeterministic()
    {
        var certificate = IssueDemoCert(Ca());
        Assert.That(certificate.Encode(), Is.EqualTo(certificate.Encode()));
    }

    [Test]
    public void Thumbprint_IsStableAcrossRoundTrip()
    {
        var certificate = IssueDemoCert(Ca());
        var decoded = PairingCertificate.Decode(certificate.Encode());
        Assert.That(decoded.Thumbprint, Is.EqualTo(certificate.Thumbprint));
    }

    [Test]
    public void VerifySignature_SucceedsWithIssuerKey_FailsWithOtherKey()
    {
        var ca = Ca();
        var certificate = IssueDemoCert(ca);
        var otherCa = CertificateAuthority.FromSeed(FixedSeed(0x99), "OTHER-CA");

        Assert.Multiple(() =>
        {
            Assert.That(certificate.VerifySignature(ca.PublicKey), Is.True);
            Assert.That(certificate.VerifySignature(otherCa.PublicKey), Is.False);
        });
    }

    [Test]
    public void VerifySignature_FailsWhenTbsTampered()
    {
        var ca = Ca();
        var encoded = IssueDemoCert(ca).Encode();
        ReplaceAscii(encoded, "SN-0001", "SN-9999");

        var tampered = PairingCertificate.Decode(encoded);

        Assert.Multiple(() =>
        {
            Assert.That(tampered.Subject.SerialNumber, Is.EqualTo("SN-9999"));
            Assert.That(tampered.VerifySignature(ca.PublicKey), Is.False);
        });
    }

    [Test]
    public void SelfSigned_VerifiesWithOwnKey()
    {
        var credentials = PairingCredentials.GenerateSelfSigned(Identity, FixedSeed(0x22));
        var certificate = credentials.Certificate;

        Assert.Multiple(() =>
        {
            Assert.That(certificate.IsSelfSigned, Is.True);
            Assert.That(certificate.VerifySelfSignature(), Is.True);
        });
    }

    [Test]
    public void IsValidAt_ChecksWindow()
    {
        var certificate = IssueDemoCert(Ca());
        Assert.Multiple(() =>
        {
            Assert.That(certificate.IsValidAt(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)), Is.True);
            Assert.That(certificate.IsValidAt(DateTimeOffset.FromUnixTimeSeconds(1_699_999_999)), Is.False);
            Assert.That(certificate.IsValidAt(DateTimeOffset.FromUnixTimeSeconds(2_000_000_001)), Is.False);
        });
    }

    [Test]
    public void Decode_MalformedData_Throws()
    {
        Assert.Throws<FormatException>(() => PairingCertificate.Decode(new byte[] { 0x01, 0x02, 0x03 }));
    }

    [Test]
    public void Decode_TrailingBytes_Throws()
    {
        var encoded = IssueDemoCert(Ca()).Encode();
        var withTrailingByte = new byte[encoded.Length + 1];
        Buffer.BlockCopy(encoded, 0, withTrailingByte, 0, encoded.Length);

        Assert.Throws<FormatException>(() => PairingCertificate.Decode(withTrailingByte));
    }

    [Test]
    public void Decode_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => PairingCertificate.Decode(null));
    }

    [Test]
    public void Encode_OfDecodedCertificate_ReproducesInputBytes()
    {
        var encoded = IssueDemoCert(Ca()).Encode();

        Assert.That(PairingCertificate.Decode(encoded).Encode(), Is.EqualTo(encoded));
    }

    [Test]
    public void IssueCertificate_ValidityBeforeUnixEpoch_Throws()
    {
        var deviceKey = PairingCryptoProvider.GenerateMLDsaKeyPair(FixedSeed(0x11));

        Assert.Throws<ArgumentOutOfRangeException>(() => Ca().IssueCertificate(Identity, deviceKey.PublicKey,
            DateTimeOffset.FromUnixTimeSeconds(-1), NotAfter, FixedSerial()));
    }

    [Test]
    public void IssueCertificate_ValidityEndsBeforeStart_Throws()
    {
        var deviceKey = PairingCryptoProvider.GenerateMLDsaKeyPair(FixedSeed(0x11));

        Assert.Throws<ArgumentOutOfRangeException>(() => Ca().IssueCertificate(Identity, deviceKey.PublicKey,
            NotAfter, NotBefore, FixedSerial()));
    }

    [Test]
    public void Thumbprints_MatchFixedVectors()
    {
        // These change only if the encoding or the deterministic signature changes.
        Assert.Multiple(() =>
        {
            Assert.That(Convert.ToHexString(PairingCryptoProvider.Sha256(Ca().EncodeCertificate())),
                Is.EqualTo("032A6E033750E07636A27B3B066CA1B976E9EB1AE681A48E6011DDF072B19BD4"));
            Assert.That(Convert.ToHexString(IssueDemoCert(Ca()).Thumbprint),
                Is.EqualTo("3581B156B0DB9917D1FFB26F654DFD0A26BB178020AC651249841BEC50FAE1B8"));
        });
    }

    [Test]
    public void IssueCertificate_ValidityFrom2050_RoundTrips()
    {
        var notAfter = new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);
        var deviceKey = PairingCryptoProvider.GenerateMLDsaKeyPair(FixedSeed(0x11));

        var certificate = Ca().IssueCertificate(Identity, deviceKey.PublicKey, NotBefore, notAfter);

        Assert.That(PairingCertificate.Decode(certificate.Encode()).NotAfter, Is.EqualTo(notAfter));
    }

    [Test]
    public void IssueCertificate_HighBitSerialNumber_RoundTrips()
    {
        var serial = Convert.FromHexString("FF00000000000001");
        var deviceKey = PairingCryptoProvider.GenerateMLDsaKeyPair(FixedSeed(0x11));

        var certificate = Ca().IssueCertificate(Identity, deviceKey.PublicKey, NotBefore, NotAfter, serial);

        Assert.That(certificate.SerialNumber, Is.EqualTo(serial));
    }

    [TestCase("", TestName = "IssueCertificate_EmptySerialNumber_Throws")]
    [TestCase("0000", TestName = "IssueCertificate_ZeroSerialNumber_Throws")]
    [TestCase("FF00000000000000000000000000000000000001", TestName = "IssueCertificate_SerialNumberTooLong_Throws")]
    public void IssueCertificate_InvalidSerialNumber_Throws(string serial)
    {
        var deviceKey = PairingCryptoProvider.GenerateMLDsaKeyPair(FixedSeed(0x11));

        Assert.Throws<ArgumentException>(() => Ca().IssueCertificate(Identity, deviceKey.PublicKey, NotBefore,
            NotAfter, Convert.FromHexString(serial)));
    }

    [Test]
    public void IssueCertificate_BlankIdentityFields_RoundTripAsEmpty()
    {
        var credentials = PairingCredentials.Generate(new DeviceIdentity("ACME Zürich", "", ""), Ca());

        Assert.Multiple(() =>
        {
            Assert.That(credentials.Certificate.Subject.Manufacturer, Is.EqualTo("ACME Zürich"));
            Assert.That(credentials.Certificate.Subject.Model, Is.Empty);
            Assert.That(credentials.Certificate.Subject.SerialNumber, Is.Empty);
        });
    }

    [Test]
    public void IssueCertificate_IdentityX509CannotCarry_Throws()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                PairingCredentials.Generate(new DeviceIdentity("", "", ""), Ca()));
            Assert.Throws<ArgumentException>(() =>
                PairingCredentials.Generate(new DeviceIdentity(new string('A', 65), "M", "1"), Ca()));
            Assert.Throws<ArgumentException>(() =>
                PairingCredentials.Generate(new DeviceIdentity("A", "M", "SN_1"), Ca()));
        });
    }

    [Test]
    public void Decode_CaCertificate_Throws()
    {
        Assert.Throws<FormatException>(() => PairingCertificate.Decode(Ca().EncodeCertificate()));
    }

    // Each case patches bytes of a valid certificate without changing any length.
    [TestCase("A003020102", "A003020101", TestName = "Decode_Version2_Throws")]
    [TestCase("0609608648016503040311", "0609608648016503040312", TestName = "Decode_OtherAlgorithm_Throws")]
    [TestCase("0603551D0F0101FF", "0603551D630101FF", TestName = "Decode_UnknownCriticalExtension_Throws")]
    [TestCase("0603551D0F0101FF", "0603551D0F010100", TestName = "Decode_EncodedDefaultCritical_Throws")]
    [TestCase("0603551D0F0101FF", "0603551D0F010101", TestName = "Decode_NonDerBoolean_Throws")]
    [TestCase("03020780", "03020640", TestName = "Decode_KeyUsageWithoutDigitalSignature_Throws")]
    [TestCase("02081020304050607080", "02089020304050607080", TestName = "Decode_NegativeSerialNumber_Throws")]
    [TestCase("02081020304050607080", "02080020304050607080", TestName = "Decode_NonMinimalSerialNumber_Throws")]
    [TestCase("060355040A", "0603550403", TestName = "Decode_DuplicateCommonName_Throws")]
    public void Decode_OutsideProfile_Throws(string original, string replacement)
    {
        var encoded = IssueDemoCert(Ca()).Encode();
        Replace(encoded, Convert.FromHexString(original), Convert.FromHexString(replacement));

        Assert.Throws<FormatException>(() => PairingCertificate.Decode(encoded));
    }

    [Test]
    public void Decode_IndefiniteLength_Throws()
    {
        var encoded = IssueDemoCert(Ca()).Encode();
        byte[] indefinite = [0x30, 0x80, .. encoded[4..], 0x00, 0x00];

        Assert.Throws<FormatException>(() => PairingCertificate.Decode(indefinite));
    }

    [Test]
    public void Decode_TruncatedAnywhere_Throws()
    {
        var encoded = IssueDemoCert(Ca()).Encode();

        for (var length = 0; length < encoded.Length; length += 7)
        {
            var truncated = encoded[..length];
            Assert.Throws<FormatException>(() => PairingCertificate.Decode(truncated));
        }
    }

#pragma warning disable SYSLIB5006 // The framework ML-DSA certificate API is still in preview
    [Test]
    public void Decode_CertificateIssuedByFramework_IsAcceptedByTrustAnchor()
    {
        Assume.That(MLDsa.IsSupported, "ML-DSA is not available on this platform");

        using var caKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
        var caRequest = new CertificateRequest(new X500DistinguishedName("CN=Factory CA, O=ACME"), caKey);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
        using var ca = caRequest.CreateSelfSigned(NotBefore, NotAfter);

        using var deviceKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddOrganizationName(Identity.Manufacturer);
        subject.AddCommonName(Identity.Model);
        subject.Add("2.5.4.5", Identity.SerialNumber, UniversalTagNumber.PrintableString);
        subject.AddCountryOrRegion("US");
        var request = new CertificateRequest(subject.Build(), deviceKey);
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var issued = request.Create(ca.SubjectName, X509SignatureGenerator.CreateForMLDsa(caKey), NotBefore,
            NotAfter, FixedSerial());

        var certificate = PairingCertificate.Decode(issued.RawData);
        var devicePublicKey = deviceKey.ExportMLDsaPublicKey();
        var caDer = ca.RawData;
        var caPem = Encoding.ASCII.GetBytes(ca.ExportCertificatePem());

        Assert.Multiple(() =>
        {
            Assert.That(certificate.Subject.ToString(), Is.EqualTo(Identity.ToString()));
            Assert.That(certificate.PublicKey, Is.EqualTo(devicePublicKey));
            Assert.That(PairingTrustAnchor.FromCaCertificate(caDer).Validate(certificate), Is.True);
            Assert.That(PairingTrustAnchor.FromCaCertificate(caPem)
                .Validate(certificate), Is.True);
        });
    }
#pragma warning restore SYSLIB5006

    private static void ReplaceAscii(byte[] data, string original, string replacement) =>
        Replace(data, Encoding.ASCII.GetBytes(original), Encoding.ASCII.GetBytes(replacement));

    private static void Replace(byte[] data, byte[] original, byte[] replacement)
    {
        var index = data.AsSpan().IndexOf(original);
        Assert.That(index, Is.GreaterThanOrEqualTo(0), "The pattern to patch was not found.");
        replacement.CopyTo(data, index);
    }

    private static byte[] FixedSeed(byte fill)
    {
        var seed = new byte[PairingCryptoProvider.MLDsaSeedSize];
        for (var i = 0; i < seed.Length; i++)
        {
            seed[i] = (byte)(fill + i);
        }

        return seed;
    }

    private static byte[] FixedSerial() => new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80 };
}
