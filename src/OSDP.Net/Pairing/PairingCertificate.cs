using System;
using System.Linq;

namespace OSDP.Net.Pairing;

/// <summary>
/// An X.509 v3 device certificate. It binds a <see cref="DeviceIdentity"/> to an ML-DSA-44 public
/// key and is signed with ML-DSA-44 (RFC 9881) by an issuing authority (a
/// <see cref="CertificateAuthority"/>, or the subject itself for a self-signed certificate).
/// </summary>
/// <remarks>
/// The subject name carries the identity as organization (manufacturer), common name (model) and
/// serialNumber (serial number), following IEEE 802.1AR. Certificates are standard DER, so they
/// can be issued and inspected with ordinary PKI tooling that supports ML-DSA. Pairing presents
/// only the device certificate; chains through intermediate authorities are not supported.
/// </remarks>
public sealed class PairingCertificate
{
    private readonly byte[] _encoded;
    private readonly X509Codec.Certificate _content;

    private PairingCertificate(byte[] encoded)
    {
        _encoded = encoded;
        _content = X509Codec.Parse(encoded);

        if (_content.IsCertificateAuthority)
        {
            throw new FormatException("A certificate authority certificate cannot identify a device.");
        }

        if (!_content.AllowsDigitalSignature)
        {
            throw new FormatException("Certificate key usage does not allow digital signatures.");
        }

        var manufacturer = _content.Subject.Find(X509Codec.OrganizationOid);
        var model = _content.Subject.Find(X509Codec.CommonNameOid);
        var serialNumber = _content.Subject.Find(X509Codec.SerialNumberOid);
        if (manufacturer == null && model == null && serialNumber == null)
        {
            throw new FormatException("Certificate subject does not identify a device.");
        }

        Subject = new DeviceIdentity(manufacturer ?? string.Empty, model ?? string.Empty,
            serialNumber ?? string.Empty);
    }

    /// <summary>Gets the issuer-assigned serial number as a big-endian unsigned integer.</summary>
    public byte[] SerialNumber => _content.SerialNumber;

    /// <summary>Gets the issuer distinguished name for display, such as <c>CN=OSDP-DEMO-CA</c>.</summary>
    public string Issuer => _content.Issuer.ToString();

    /// <summary>Gets the start of the validity window.</summary>
    public DateTimeOffset NotBefore => _content.NotBefore;

    /// <summary>Gets the end of the validity window.</summary>
    public DateTimeOffset NotAfter => _content.NotAfter;

    /// <summary>Gets the subject device identity.</summary>
    public DeviceIdentity Subject { get; }

    /// <summary>Gets the 1312-byte ML-DSA-44 subject public key.</summary>
    public byte[] PublicKey => _content.PublicKey;

    /// <summary>Gets the 2420-byte ML-DSA-44 signature over the to-be-signed content.</summary>
    public byte[] Signature => _content.Signature;

    /// <summary>
    /// Gets a value indicating whether the certificate names itself as issuer. Use
    /// <see cref="VerifySelfSignature"/> to check the signature.
    /// </summary>
    public bool IsSelfSigned => _content.Issuer.Encoded.SequenceEqual(_content.Subject.Encoded);

    /// <summary>
    /// Gets the SHA-256 thumbprint of the DER encoding, which is the standard X.509 SHA-256
    /// fingerprint. Used for pinning and by-reference presentation.
    /// </summary>
    public byte[] Thumbprint => PairingCryptoProvider.Sha256(_encoded);

    internal byte[] IssuerName => _content.Issuer.Encoded;

    internal byte[] AuthorityKeyIdentifier => _content.AuthorityKeyIdentifier;

    /// <summary>Returns the DER encoding of the certificate.</summary>
    public byte[] Encode() => (byte[])_encoded.Clone();

    /// <summary>
    /// Verifies the certificate signature against the supplied issuer ML-DSA-44 public key.
    /// </summary>
    /// <param name="issuerPublicKey">The 1312-byte issuer public key.</param>
    /// <returns><c>true</c> if the signature is valid; otherwise <c>false</c>.</returns>
    public bool VerifySignature(byte[] issuerPublicKey) =>
        PairingCryptoProvider.MLDsaVerify(issuerPublicKey, _content.TbsBytes, Signature);

    /// <summary>
    /// Verifies a self-signed certificate against its own subject public key.
    /// </summary>
    /// <returns><c>true</c> if self-signed and the signature is valid; otherwise <c>false</c>.</returns>
    public bool VerifySelfSignature() => IsSelfSigned && VerifySignature(PublicKey);

    /// <summary>
    /// Returns whether the certificate is within its validity window at the supplied time.
    /// </summary>
    /// <param name="now">The reference time.</param>
    public bool IsValidAt(DateTimeOffset now) => now >= NotBefore && now <= NotAfter;

    /// <summary>Parses a certificate from its DER encoding.</summary>
    /// <param name="data">The encoded certificate bytes.</param>
    /// <returns>The decoded certificate.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="data"/> is null.</exception>
    /// <exception cref="FormatException">
    /// Thrown when the encoding is not DER, is not an ML-DSA-44 device certificate, has an
    /// unsupported critical extension, or bytes follow the certificate.
    /// </exception>
    public static PairingCertificate Decode(byte[] data)
    {
        if (data == null)
        {
            throw new ArgumentNullException(nameof(data));
        }

        return new PairingCertificate((byte[])data.Clone());
    }

    /// <summary>
    /// Issues a certificate. A null <paramref name="issuerName"/> creates a self-signed certificate.
    /// </summary>
    internal static PairingCertificate Create(byte[] serialNumber, byte[] issuerName, byte[] issuerKeyIdentifier,
        DateTimeOffset notBefore, DateTimeOffset notAfter, DeviceIdentity subject, byte[] subjectPublicKey,
        byte[] signingPrivateKey)
    {
        var serial = serialNumber?.SkipWhile(value => value == 0).ToArray();
        if (serial == null || serial.Length == 0 ||
            serial.Length + (serial[0] >= 0x80 ? 1 : 0) > X509Codec.MaximumSerialNumberSize)
        {
            throw new ArgumentException(
                $"Serial number must be positive and at most {X509Codec.MaximumSerialNumberSize} bytes.",
                nameof(serialNumber));
        }

        if (notBefore.ToUnixTimeSeconds() < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(notBefore), "Validity cannot start before the Unix epoch.");
        }

        if (notAfter < notBefore)
        {
            throw new ArgumentOutOfRangeException(nameof(notAfter), "Validity cannot end before it starts.");
        }

        var subjectName = X509Codec.EncodeName((X509Codec.OrganizationOid, subject.Manufacturer),
            (X509Codec.CommonNameOid, subject.Model), (X509Codec.SerialNumberOid, subject.SerialNumber));
        var tbs = X509Codec.EncodeDeviceTbs(serial, issuerName ?? subjectName, notBefore.ToUniversalTime(),
            notAfter.ToUniversalTime(), subjectName, subjectPublicKey, issuerKeyIdentifier);
        return new PairingCertificate(
            X509Codec.EncodeCertificate(tbs, PairingCryptoProvider.MLDsaSign(signingPrivateKey, tbs)));
    }

    /// <summary>Returns a random positive 8-byte serial number.</summary>
    internal static byte[] RandomSerialNumber()
    {
        var serial = PairingCryptoProvider.RandomBytes(8);
        serial[0] = (byte)((serial[0] & 0x7F) | 0x40);
        return serial;
    }
}
