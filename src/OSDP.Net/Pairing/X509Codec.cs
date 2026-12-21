using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Linq;

namespace OSDP.Net.Pairing;

/// <summary>
/// DER encode/parse for the X.509 v3 (RFC 5280) certificate profile used by pairing. Keys and
/// signatures are ML-DSA-44 as profiled for X.509 by RFC 9881.
/// </summary>
/// <remarks>
/// The framework <c>X509Certificate2</c> cannot be used: it has no ML-DSA support on .NET 8 or
/// .NET Standard 2.0, and on .NET 10 the support depends on the operating system. Parsing accepts
/// DER only, and every deviation from the profile surfaces as a <see cref="FormatException"/>.
/// </remarks>
internal static class X509Codec
{
    internal const string OrganizationOid = "2.5.4.10";
    internal const string CommonNameOid = "2.5.4.3";
    internal const string SerialNumberOid = "2.5.4.5";

    /// <summary>Upper bound RFC 5280 places on the name attributes used by the profile.</summary>
    internal const int MaximumAttributeLength = 64;

    /// <summary>Longest serial number, in content octets, allowed by RFC 5280.</summary>
    internal const int MaximumSerialNumberSize = 20;

    private const string MLDsa44Oid = "2.16.840.1.101.3.4.3.17";
    private const string SubjectKeyIdentifierOid = "2.5.29.14";
    private const string KeyUsageOid = "2.5.29.15";
    private const string BasicConstraintsOid = "2.5.29.19";
    private const string AuthorityKeyIdentifierOid = "2.5.29.35";

    private const int Version3 = 2;
    private const int KeyIdentifierSize = 20;

    // RFC 5280 requires UTCTime through 2049 and GeneralizedTime from 2050.
    private const int LastUtcTimeYear = 2049;

    // KeyUsage is a named bit list: bit 0 is digitalSignature and bit 5 is keyCertSign.
    private const byte DigitalSignatureBit = 0x80;
    private const byte KeyCertSignBit = 0x04;

    private static readonly Asn1Tag VersionTag = new(TagClass.ContextSpecific, 0, true);
    private static readonly Asn1Tag ExtensionsTag = new(TagClass.ContextSpecific, 3, true);
    private static readonly Asn1Tag KeyIdentifierTag = new(TagClass.ContextSpecific, 0);

    /// <summary>A distinguished name, kept as encoded so that names compare byte for byte.</summary>
    internal sealed class Name
    {
        internal byte[] Encoded { get; init; }
        internal IReadOnlyList<KeyValuePair<string, string>> Attributes { get; init; }

        /// <summary>Returns the value of an attribute that may appear at most once.</summary>
        internal string Find(string oid)
        {
            var values = Attributes.Where(attribute => attribute.Key == oid).ToArray();
            if (values.Length > 1)
            {
                throw new FormatException($"Name attribute {oid} appears more than once.");
            }

            return values.Length == 0 ? null : values[0].Value;
        }

        public override string ToString() => string.Join(", ", Attributes.Select(attribute =>
            $"{AttributeLabel(attribute.Key)}={attribute.Value}"));
    }

    /// <summary>The fields of a parsed certificate that the pairing profile uses.</summary>
    internal sealed class Certificate
    {
        internal byte[] TbsBytes { get; set; }
        internal byte[] SerialNumber { get; set; }
        internal Name Issuer { get; set; }
        internal DateTimeOffset NotBefore { get; set; }
        internal DateTimeOffset NotAfter { get; set; }
        internal Name Subject { get; set; }
        internal byte[] PublicKey { get; set; }
        internal byte[] Signature { get; set; }
        internal byte[] AuthorityKeyIdentifier { get; set; }
        internal byte[] SubjectKeyIdentifier { get; set; }
        internal bool IsCertificateAuthority { get; set; }

        /// <summary>The first key usage octet, or null when the extension is absent.</summary>
        internal byte? KeyUsage { get; set; }

        internal bool AllowsDigitalSignature => KeyUsage is null || (KeyUsage & DigitalSignatureBit) != 0;
        internal bool AllowsCertificateSigning => KeyUsage is null || (KeyUsage & KeyCertSignBit) != 0;
    }

    /// <summary>
    /// Derives a key identifier as the leftmost 160 bits of the SHA-256 hash of the public key
    /// (RFC 7093 method 1).
    /// </summary>
    internal static byte[] KeyIdentifier(byte[] publicKey)
    {
        var identifier = new byte[KeyIdentifierSize];
        Buffer.BlockCopy(PairingCryptoProvider.Sha256(publicKey), 0, identifier, 0, identifier.Length);
        return identifier;
    }

    /// <summary>
    /// Encodes a name with one attribute per RDN. Empty attributes are left out because X.509
    /// does not allow empty attribute values.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when a value cannot be represented.</exception>
    internal static byte[] EncodeName(params (string oid, string value)[] attributes)
    {
        var present = attributes.Where(attribute => !string.IsNullOrEmpty(attribute.value)).ToArray();
        if (present.Length == 0)
        {
            throw new ArgumentException("A certificate name needs at least one attribute with a value.",
                nameof(attributes));
        }

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            foreach (var (oid, value) in present)
            {
                if (value.Length > MaximumAttributeLength)
                {
                    throw new ArgumentException(
                        $"{AttributeLabel(oid)} '{value}' is longer than {MaximumAttributeLength} characters.",
                        nameof(attributes));
                }

                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier(oid);
                    try
                    {
                        // The serialNumber attribute is defined as a PrintableString.
                        writer.WriteCharacterString(
                            oid == SerialNumberOid ? UniversalTagNumber.PrintableString : UniversalTagNumber.UTF8String,
                            value);
                    }
                    catch (System.Text.EncoderFallbackException exception)
                    {
                        throw new ArgumentException(
                            $"{AttributeLabel(oid)} '{value}' contains characters an X.509 certificate cannot carry.",
                            nameof(attributes), exception);
                    }
                }
            }
        }

        return writer.Encode();
    }

    /// <summary>Encodes the to-be-signed content of an end-entity (device) certificate.</summary>
    internal static byte[] EncodeDeviceTbs(byte[] serialNumber, byte[] issuer, DateTimeOffset notBefore,
        DateTimeOffset notAfter, byte[] subject, byte[] publicKey, byte[] authorityKeyIdentifier) =>
        EncodeTbs(serialNumber, issuer, notBefore, notAfter, subject, publicKey, writer =>
        {
            if (authorityKeyIdentifier != null)
            {
                WriteExtension(writer, AuthorityKeyIdentifierOid, false, value =>
                {
                    using (value.PushSequence())
                    {
                        value.WriteOctetString(authorityKeyIdentifier, KeyIdentifierTag);
                    }
                });
            }

            WriteExtension(writer, KeyUsageOid, true,
                value => value.WriteBitString(new[] { DigitalSignatureBit }, 7));
        });

    /// <summary>Encodes the to-be-signed content of a self-signed certificate authority certificate.</summary>
    internal static byte[] EncodeAuthorityTbs(byte[] serialNumber, byte[] name, DateTimeOffset notBefore,
        DateTimeOffset notAfter, byte[] publicKey) =>
        EncodeTbs(serialNumber, name, notBefore, notAfter, name, publicKey, writer =>
        {
            WriteExtension(writer, SubjectKeyIdentifierOid, false,
                value => value.WriteOctetString(KeyIdentifier(publicKey)));
            WriteExtension(writer, KeyUsageOid, true,
                value => value.WriteBitString(new[] { KeyCertSignBit }, 2));
            WriteExtension(writer, BasicConstraintsOid, true, value =>
            {
                using (value.PushSequence())
                {
                    value.WriteBoolean(true);
                    value.WriteInteger(0); // Pairing presents leaf certificates only, so no intermediates.
                }
            });
        });

    /// <summary>Wraps to-be-signed content and its ML-DSA-44 signature into a certificate.</summary>
    internal static byte[] EncodeCertificate(byte[] tbs, byte[] signature)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteEncodedValue(tbs);
            WriteAlgorithm(writer);
            writer.WriteBitString(signature);
        }

        return writer.Encode();
    }

    /// <summary>Parses exactly one DER certificate.</summary>
    /// <exception cref="FormatException">
    /// Thrown when the data is not DER, falls outside the profile, or bytes follow the certificate.
    /// </exception>
    internal static Certificate Parse(byte[] data)
    {
        try
        {
            var reader = new AsnReader(data, AsnEncodingRules.DER);
            var outer = reader.ReadSequence();
            reader.ThrowIfNotEmpty();

            var certificate = new Certificate { TbsBytes = outer.PeekEncodedValue().ToArray() };
            ReadTbs(outer.ReadSequence(), certificate);
            ReadAlgorithm(outer);
            certificate.Signature = ReadWholeBytes(outer, PairingCryptoProvider.MLDsaSignatureSize, "signature");
            outer.ThrowIfNotEmpty();
            return certificate;
        }
        catch (AsnContentException exception)
        {
            throw new FormatException($"Invalid X.509 certificate: {exception.Message}", exception);
        }
    }

    private static byte[] EncodeTbs(byte[] serialNumber, byte[] issuer, DateTimeOffset notBefore,
        DateTimeOffset notAfter, byte[] subject, byte[] publicKey, Action<AsnWriter> writeExtensions)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(VersionTag))
            {
                writer.WriteInteger(Version3);
            }

            writer.WriteIntegerUnsigned(serialNumber);
            WriteAlgorithm(writer);
            writer.WriteEncodedValue(issuer);

            using (writer.PushSequence())
            {
                WriteTime(writer, notBefore);
                WriteTime(writer, notAfter);
            }

            writer.WriteEncodedValue(subject);

            using (writer.PushSequence())
            {
                WriteAlgorithm(writer);
                writer.WriteBitString(publicKey);
            }

            using (writer.PushSequence(ExtensionsTag))
            using (writer.PushSequence())
            {
                writeExtensions(writer);
            }
        }

        return writer.Encode();
    }

    private static void ReadTbs(AsnReader tbs, Certificate certificate)
    {
        var version = tbs.ReadSequence(VersionTag);
        if (!version.TryReadInt32(out var versionNumber) || versionNumber != Version3)
        {
            throw new FormatException("Only X.509 version 3 certificates are supported.");
        }

        version.ThrowIfNotEmpty();

        certificate.SerialNumber = ReadSerialNumber(tbs);
        ReadAlgorithm(tbs);
        certificate.Issuer = ReadName(tbs);

        var validity = tbs.ReadSequence();
        certificate.NotBefore = ReadTime(validity);
        certificate.NotAfter = ReadTime(validity);
        validity.ThrowIfNotEmpty();

        certificate.Subject = ReadName(tbs);

        var publicKeyInfo = tbs.ReadSequence();
        ReadAlgorithm(publicKeyInfo);
        certificate.PublicKey =
            ReadWholeBytes(publicKeyInfo, PairingCryptoProvider.MLDsaPublicKeySize, "public key");
        publicKeyInfo.ThrowIfNotEmpty();

        if (tbs.HasData)
        {
            // Also rejects the obsolete issuer and subject unique identifiers.
            var wrapper = tbs.ReadSequence(ExtensionsTag);
            ReadExtensions(wrapper.ReadSequence(), certificate);
            wrapper.ThrowIfNotEmpty();
        }

        tbs.ThrowIfNotEmpty();
    }

    private static void ReadExtensions(AsnReader extensions, Certificate certificate)
    {
        var seen = new HashSet<string>();
        do
        {
            var extension = extensions.ReadSequence();
            var oid = extension.ReadObjectIdentifier();
            if (!seen.Add(oid))
            {
                throw new FormatException($"Certificate extension {oid} appears more than once.");
            }

            var critical = false;
            if (extension.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean))
            {
                critical = extension.ReadBoolean();
                if (!critical)
                {
                    throw new FormatException("DER does not allow a default value to be encoded.");
                }
            }

            var value = new AsnReader(extension.ReadOctetString(), AsnEncodingRules.DER);
            extension.ThrowIfNotEmpty();

            switch (oid)
            {
                case AuthorityKeyIdentifierOid:
                    var authority = value.ReadSequence();
                    if (authority.HasData && authority.PeekTag().HasSameClassAndValue(KeyIdentifierTag))
                    {
                        certificate.AuthorityKeyIdentifier = authority.ReadOctetString(KeyIdentifierTag);
                    }

                    break;
                case SubjectKeyIdentifierOid:
                    certificate.SubjectKeyIdentifier = value.ReadOctetString();
                    break;
                case KeyUsageOid:
                    var usage = value.ReadBitString(out _);
                    certificate.KeyUsage = usage.Length == 0 ? (byte)0 : usage[0];
                    break;
                case BasicConstraintsOid:
                    var constraints = value.ReadSequence();
                    certificate.IsCertificateAuthority = constraints.HasData &&
                                                         constraints.PeekTag()
                                                             .HasSameClassAndValue(Asn1Tag.Boolean) &&
                                                         constraints.ReadBoolean();
                    break;
                default:
                    if (critical)
                    {
                        throw new FormatException($"Unsupported critical certificate extension {oid}.");
                    }

                    continue;
            }

            value.ThrowIfNotEmpty();
        } while (extensions.HasData);
    }

    private static byte[] ReadSerialNumber(AsnReader reader)
    {
        var content = reader.ReadIntegerBytes().ToArray();
        if (content.Length > MaximumSerialNumberSize || content[0] >= 0x80 ||
            (content.Length == 1 && content[0] == 0))
        {
            throw new FormatException(
                $"Certificate serial number must be positive and at most {MaximumSerialNumberSize} bytes.");
        }

        // Drop the sign octet so the value matches what the issuer supplied.
        return content[0] == 0 ? content.Skip(1).ToArray() : content;
    }

    private static Name ReadName(AsnReader reader)
    {
        var encoded = reader.PeekEncodedValue().ToArray();
        var attributes = new List<KeyValuePair<string, string>>();

        var sequence = reader.ReadSequence();
        while (sequence.HasData)
        {
            var set = sequence.ReadSetOf();
            do
            {
                var attribute = set.ReadSequence();
                var oid = attribute.ReadObjectIdentifier();
                attributes.Add(new KeyValuePair<string, string>(oid, ReadAttributeValue(attribute, oid)));
                attribute.ThrowIfNotEmpty();
            } while (set.HasData);
        }

        return new Name { Encoded = encoded, Attributes = attributes };
    }

    private static string ReadAttributeValue(AsnReader attribute, string oid)
    {
        switch (oid)
        {
            case SerialNumberOid:
                return attribute.ReadCharacterString(UniversalTagNumber.PrintableString);
            case OrganizationOid:
            case CommonNameOid:
                var isPrintable = attribute.PeekTag()
                    .HasSameClassAndValue(new Asn1Tag(UniversalTagNumber.PrintableString));
                return attribute.ReadCharacterString(isPrintable
                    ? UniversalTagNumber.PrintableString
                    : UniversalTagNumber.UTF8String);
            default:
                return "#" + BitConverter.ToString(attribute.ReadEncodedValue().ToArray())
                    .Replace("-", string.Empty);
        }
    }

    private static string AttributeLabel(string oid) => oid switch
    {
        OrganizationOid => "O",
        CommonNameOid => "CN",
        SerialNumberOid => "serialNumber",
        _ => oid
    };

    private static void WriteTime(AsnWriter writer, DateTimeOffset value)
    {
        if (value.Year <= LastUtcTimeYear)
        {
            writer.WriteUtcTime(value, LastUtcTimeYear);
        }
        else
        {
            writer.WriteGeneralizedTime(value, omitFractionalSeconds: true);
        }
    }

    private static DateTimeOffset ReadTime(AsnReader reader)
    {
        if (reader.PeekTag().HasSameClassAndValue(Asn1Tag.UtcTime))
        {
            return reader.ReadUtcTime(LastUtcTimeYear);
        }

        var value = reader.ReadGeneralizedTime();
        if (value.Year <= LastUtcTimeYear || value.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new FormatException("Certificate validity uses a time encoding RFC 5280 does not allow.");
        }

        return value;
    }

    private static void WriteAlgorithm(AsnWriter writer)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(MLDsa44Oid);
        }
    }

    private static void ReadAlgorithm(AsnReader reader)
    {
        var algorithm = reader.ReadSequence();
        if (algorithm.ReadObjectIdentifier() != MLDsa44Oid)
        {
            throw new FormatException("Only ML-DSA-44 keys and signatures are supported.");
        }

        // RFC 9881 requires the parameters to be absent.
        algorithm.ThrowIfNotEmpty();
    }

    private static byte[] ReadWholeBytes(AsnReader reader, int expectedSize, string description)
    {
        var value = reader.ReadBitString(out var unusedBitCount);
        if (unusedBitCount != 0 || value.Length != expectedSize)
        {
            throw new FormatException($"Certificate {description} must be {expectedSize} bytes.");
        }

        return value;
    }

    private static void WriteExtension(AsnWriter writer, string oid, bool critical, Action<AsnWriter> writeValue)
    {
        var value = new AsnWriter(AsnEncodingRules.DER);
        writeValue(value);

        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(oid);
            if (critical)
            {
                writer.WriteBoolean(true);
            }

            writer.WriteOctetString(value.Encode());
        }
    }
}
