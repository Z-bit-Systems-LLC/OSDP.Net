using System;
using System.Formats.Cbor;
using System.Text;

namespace OSDP.Net.Pairing;

/// <summary>
/// A compact, C.509-style device certificate encoded as deterministic CBOR. It binds a
/// <see cref="DeviceIdentity"/> to an ML-DSA-44 public key and is signed with ML-DSA-44 by
/// an issuing authority (a <see cref="CertificateAuthority"/> or the subject itself for a
/// self-signed certificate).
/// </summary>
/// <remarks>
/// The encoding is intentionally small enough for the OSDP link and constrained-PD storage.
/// It is not an X.509 certificate and carries no path-validation state; it is used only as a
/// signed carrier of a device identity and its verification key within the pairing profile.
/// </remarks>
public sealed class C509Certificate
{
    /// <summary>Algorithm identifier value denoting ML-DSA-44 (FIPS 204).</summary>
    public const int AlgorithmMLDsa44 = 1;

    /// <summary>The issuer string used to mark a self-signed certificate.</summary>
    public const string SelfIssuer = "self";

    private const int CurrentVersion = 1;
    private const int SerialNumberSize = 8;
    private static readonly byte[] SignatureDomain = Encoding.UTF8.GetBytes("OSDP-C509-v1");

    private C509Certificate(byte[] serialNumber, string issuer, long notBefore, long notAfter,
        DeviceIdentity subject, byte[] publicKey, byte[] signature)
    {
        SerialNumber = serialNumber;
        Issuer = issuer;
        NotBefore = notBefore;
        NotAfter = notAfter;
        Subject = subject;
        PublicKey = publicKey;
        Signature = signature;
    }

    /// <summary>Gets the 8-byte issuer-assigned serial number.</summary>
    public byte[] SerialNumber { get; }

    /// <summary>Gets the issuer name, or <see cref="SelfIssuer"/> for a self-signed certificate.</summary>
    public string Issuer { get; }

    /// <summary>Gets the start of the validity window as Unix time in seconds.</summary>
    public long NotBefore { get; }

    /// <summary>Gets the end of the validity window as Unix time in seconds.</summary>
    public long NotAfter { get; }

    /// <summary>Gets the subject device identity.</summary>
    public DeviceIdentity Subject { get; }

    /// <summary>Gets the 1312-byte ML-DSA-44 subject public key.</summary>
    public byte[] PublicKey { get; }

    /// <summary>Gets the 2420-byte ML-DSA-44 signature over the to-be-signed content.</summary>
    public byte[] Signature { get; }

    /// <summary>Gets a value indicating whether this certificate is self-signed.</summary>
    public bool IsSelfSigned => Issuer == SelfIssuer;

    /// <summary>
    /// Gets the SHA-256 thumbprint of the canonical certificate encoding. Stable across
    /// encode/decode round-trips and used for by-reference presentation.
    /// </summary>
    public byte[] Thumbprint => PairingCryptoProvider.Sha256(Encode());

    /// <summary>
    /// Encodes the certificate as canonical CBOR: a two-element array of the to-be-signed
    /// content and the signature.
    /// </summary>
    public byte[] Encode()
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(2);
        WriteTbs(writer);
        writer.WriteByteString(Signature);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>
    /// Verifies the certificate signature against the supplied issuer ML-DSA-44 public key.
    /// </summary>
    /// <param name="issuerPublicKey">The 1312-byte issuer public key.</param>
    /// <returns><c>true</c> if the signature is valid; otherwise <c>false</c>.</returns>
    public bool VerifySignature(byte[] issuerPublicKey) =>
        PairingCryptoProvider.MLDsaVerify(issuerPublicKey, SignedMessage(), Signature);

    /// <summary>
    /// Verifies a self-signed certificate against its own subject public key.
    /// </summary>
    /// <returns><c>true</c> if self-signed and the signature is valid; otherwise <c>false</c>.</returns>
    public bool VerifySelfSignature() => IsSelfSigned && VerifySignature(PublicKey);

    /// <summary>
    /// Returns whether the certificate is within its validity window at the supplied time.
    /// </summary>
    /// <param name="now">The reference time.</param>
    public bool IsValidAt(DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds();
        return seconds >= NotBefore && seconds <= NotAfter;
    }

    /// <summary>Parses a certificate from its canonical CBOR encoding.</summary>
    /// <param name="data">The encoded certificate bytes.</param>
    /// <returns>The decoded certificate.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="data"/> is null.</exception>
    /// <exception cref="FormatException">
    /// Thrown when the encoding is malformed or not canonical, or bytes follow the certificate.
    /// </exception>
    public static C509Certificate Decode(byte[] data)
    {
        if (data == null)
        {
            throw new ArgumentNullException(nameof(data));
        }

        return PairingCbor.Decode(data, reader =>
        {
            reader.ReadArrayStart(2, "C.509 certificate");
            var (serialNumber, issuer, notBefore, notAfter, subject, publicKey) = ReadTbs(reader);
            var signature = reader.ReadByteString();
            reader.ReadEndArray();
            return new C509Certificate(serialNumber, issuer, notBefore, notAfter, subject, publicKey, signature);
        });
    }

    internal static C509Certificate Create(byte[] serialNumber, string issuer, long notBefore, long notAfter,
        DeviceIdentity subject, byte[] subjectPublicKey, byte[] signingPrivateKey)
    {
        if (serialNumber == null || serialNumber.Length != SerialNumberSize)
        {
            throw new ArgumentException($"Serial number must be {SerialNumberSize} bytes.", nameof(serialNumber));
        }

        // The validity window is encoded as CBOR unsigned integers, so it cannot start before 1970.
        if (notBefore < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(notBefore), "Validity cannot start before the Unix epoch.");
        }

        if (notAfter < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(notAfter), "Validity cannot end before the Unix epoch.");
        }

        var unsigned = new C509Certificate(serialNumber, issuer, notBefore, notAfter, subject, subjectPublicKey,
            Array.Empty<byte>());
        var signature = PairingCryptoProvider.MLDsaSign(signingPrivateKey, unsigned.SignedMessage());
        return new C509Certificate(serialNumber, issuer, notBefore, notAfter, subject, subjectPublicKey, signature);
    }

    private byte[] SignedMessage()
    {
        var tbs = EncodeTbs();
        var message = new byte[SignatureDomain.Length + tbs.Length];
        Buffer.BlockCopy(SignatureDomain, 0, message, 0, SignatureDomain.Length);
        Buffer.BlockCopy(tbs, 0, message, SignatureDomain.Length, tbs.Length);
        return message;
    }

    private byte[] EncodeTbs()
    {
        var writer = PairingCbor.CreateWriter();
        WriteTbs(writer);
        return writer.Encode();
    }

    private void WriteTbs(CborWriter writer)
    {
        writer.WriteStartArray(8);
        writer.WriteUInt32(CurrentVersion);
        writer.WriteByteString(SerialNumber);
        writer.WriteTextString(Issuer);

        writer.WriteStartArray(2);
        writer.WriteUInt64(checked((ulong)NotBefore));
        writer.WriteUInt64(checked((ulong)NotAfter));
        writer.WriteEndArray();

        writer.WriteStartArray(3);
        writer.WriteTextString(Subject.Manufacturer);
        writer.WriteTextString(Subject.Model);
        writer.WriteTextString(Subject.SerialNumber);
        writer.WriteEndArray();

        writer.WriteUInt32(AlgorithmMLDsa44);
        writer.WriteByteString(PublicKey);
        writer.WriteUInt32(AlgorithmMLDsa44);
        writer.WriteEndArray();
    }

    private static (byte[] serialNumber, string issuer, long notBefore, long notAfter, DeviceIdentity subject, byte[]
        publicKey) ReadTbs(CborReader reader)
    {
        reader.ReadArrayStart(8, "C.509 to-be-signed content");

        if (reader.ReadUInt32() != CurrentVersion)
        {
            throw new FormatException("Unsupported C.509 certificate version.");
        }

        var serialNumber = reader.ReadByteString();
        var issuer = reader.ReadTextString();

        reader.ReadArrayStart(2, "C.509 validity");
        var notBefore = reader.ReadNonNegativeInt64();
        var notAfter = reader.ReadNonNegativeInt64();
        reader.ReadEndArray();

        reader.ReadArrayStart(3, "C.509 subject");
        var subject = new DeviceIdentity(reader.ReadTextString(), reader.ReadTextString(), reader.ReadTextString());
        reader.ReadEndArray();

        var publicKeyAlgorithm = reader.ReadUInt32();
        var publicKey = reader.ReadByteString();
        var signatureAlgorithm = reader.ReadUInt32();
        reader.ReadEndArray();

        if (publicKeyAlgorithm != AlgorithmMLDsa44 || signatureAlgorithm != AlgorithmMLDsa44)
        {
            throw new FormatException("Only ML-DSA-44 keys and signatures are supported.");
        }

        return (serialNumber, issuer, notBefore, notAfter, subject, publicKey);
    }
}
