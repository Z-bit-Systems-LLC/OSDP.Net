using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OSDP.Net.Pairing;

/// <summary>
/// Describes which peer certificates a side is willing to accept during pairing: those issued by a
/// trusted certificate authority, those with a pinned thumbprint, or, on a PD that has no way to
/// check the ACU, any certificate.
/// </summary>
public sealed class PairingTrustAnchor
{
    private readonly byte[] _caPublicKey;
    private readonly byte[] _caName;
    private readonly byte[] _caKeyIdentifier;
    private readonly HashSet<string> _pinnedThumbprints;

    private PairingTrustAnchor(byte[] caPublicKey, byte[] caName, byte[] caKeyIdentifier,
        HashSet<string> pinnedThumbprints)
    {
        _caPublicKey = caPublicKey;
        _caName = caName;
        _caKeyIdentifier = caKeyIdentifier;
        _pinnedThumbprints = pinnedThumbprints;
    }

    /// <summary>Gets a value indicating whether this anchor validates against a CA.</summary>
    public bool IsCaAnchor => _caPublicKey != null;

    /// <summary>
    /// Gets a value indicating whether this anchor accepts any ACU without checking who issued its
    /// certificate. See <see cref="ForUnverifiedACU"/>.
    /// </summary>
    public bool AcceptsUnverifiedACU => _caPublicKey == null && _pinnedThumbprints == null;

    /// <summary>Creates a trust anchor that accepts any certificate issued by the given CA.</summary>
    /// <param name="certificateAuthority">The trusted certificate authority.</param>
    public static PairingTrustAnchor FromCa(CertificateAuthority certificateAuthority)
    {
        if (certificateAuthority == null)
        {
            throw new ArgumentNullException(nameof(certificateAuthority));
        }

        return FromCaCertificate(certificateAuthority.EncodeCertificate());
    }

    /// <summary>
    /// Creates a trust anchor from an X.509 CA certificate. Accepted peer certificates must name
    /// this CA as their issuer, match its key identifier when both certificates carry one, and be
    /// signed by its key.
    /// </summary>
    /// <remarks>
    /// The CA certificate is trusted because the caller supplies it, so its own signature and
    /// validity window are not checked.
    /// </remarks>
    /// <param name="caCertificate">The ML-DSA-44 CA certificate, encoded as DER or PEM.</param>
    /// <exception cref="FormatException">Thrown when the data is not a supported CA certificate.</exception>
    public static PairingTrustAnchor FromCaCertificate(byte[] caCertificate)
    {
        if (caCertificate == null)
        {
            throw new ArgumentNullException(nameof(caCertificate));
        }

        var certificate = X509Codec.Parse(DecodePem(caCertificate));
        if (!certificate.IsCertificateAuthority || !certificate.AllowsCertificateSigning)
        {
            throw new FormatException("The certificate does not belong to a certificate authority.");
        }

        return new PairingTrustAnchor(certificate.PublicKey, certificate.Subject.Encoded,
            certificate.SubjectKeyIdentifier, null);
    }

    /// <summary>
    /// Creates a trust anchor that accepts any certificate signed by the given CA public key. The
    /// issuer name is not checked; prefer <see cref="FromCaCertificate"/> when the CA certificate
    /// is available.
    /// </summary>
    /// <param name="caPublicKey">The 1312-byte ML-DSA-44 CA public key.</param>
    public static PairingTrustAnchor FromCaPublicKey(byte[] caPublicKey)
    {
        if (caPublicKey == null)
        {
            throw new ArgumentNullException(nameof(caPublicKey));
        }

        return new PairingTrustAnchor((byte[])caPublicKey.Clone(), null, null, null);
    }

    /// <summary>
    /// Creates a trust anchor that accepts only certificates whose thumbprint is pinned. Suitable
    /// for self-signed certificates.
    /// </summary>
    /// <param name="thumbprints">The set of accepted SHA-256 certificate thumbprints.</param>
    public static PairingTrustAnchor FromPinnedThumbprints(IEnumerable<byte[]> thumbprints)
    {
        if (thumbprints == null)
        {
            throw new ArgumentNullException(nameof(thumbprints));
        }

        var pinned = new HashSet<string>(thumbprints.Select(ToHex), StringComparer.OrdinalIgnoreCase);
        if (pinned.Count == 0)
        {
            throw new ArgumentException("At least one thumbprint is required.", nameof(thumbprints));
        }

        return new PairingTrustAnchor(null, null, null, pinned);
    }

    /// <summary>
    /// Creates a trust anchor for a PD that has no CA certificate or thumbprint to check the ACU
    /// against. It accepts any ACU certificate, so the PD does not authenticate the ACU.
    /// </summary>
    /// <remarks>
    /// The ACU still has to prove that it holds the private key of the certificate it sends, but the
    /// identity in that certificate is only a claim. Because any ACU can pair, the PD must refuse to
    /// pair once it holds a key: <see cref="PairingConfiguration.RePairingPolicy"/> must be
    /// <see cref="RePairingPolicy.Deny"/> and <see cref="PairingConfiguration.ScbkIsProvisioned"/>
    /// must be set, or the device does not start. An ACU cannot use this trust anchor.
    /// </remarks>
    public static PairingTrustAnchor ForUnverifiedACU() => new(null, null, null, null);

    /// <summary>
    /// Validates a peer certificate against this trust anchor. For a CA anchor the certificate
    /// signature must verify under the CA public key; for a pinned anchor the certificate must be
    /// self-consistent and its thumbprint must be pinned; an anchor for an unverified ACU accepts any
    /// certificate. When <paramref name="now"/> is supplied, the certificate validity window is also
    /// enforced.
    /// </summary>
    /// <param name="certificate">The peer certificate to validate.</param>
    /// <param name="now">Optional reference time for validity-window enforcement.</param>
    /// <returns><c>true</c> if the certificate is acceptable; otherwise <c>false</c>.</returns>
    public bool Validate(PairingCertificate certificate, DateTimeOffset? now = null)
    {
        if (certificate == null)
        {
            return false;
        }

        if (now.HasValue && !certificate.IsValidAt(now.Value))
        {
            return false;
        }

        if (IsCaAnchor)
        {
            return IsIssuedByCa(certificate) && certificate.VerifySignature(_caPublicKey);
        }

        if (AcceptsUnverifiedACU)
        {
            return true;
        }

        return certificate.VerifySelfSignature() && _pinnedThumbprints.Contains(ToHex(certificate.Thumbprint));
    }

    private bool IsIssuedByCa(PairingCertificate certificate)
    {
        if (_caName != null && !_caName.SequenceEqual(certificate.IssuerName))
        {
            return false;
        }

        return _caKeyIdentifier == null || certificate.AuthorityKeyIdentifier == null ||
               _caKeyIdentifier.SequenceEqual(certificate.AuthorityKeyIdentifier);
    }

    /// <summary>Returns the DER content of a PEM certificate, or the data unchanged if it is not PEM.</summary>
    private static byte[] DecodePem(byte[] data)
    {
        const string header = "-----BEGIN CERTIFICATE-----";
        const string footer = "-----END CERTIFICATE-----";

        var text = Encoding.ASCII.GetString(data);
        var start = text.IndexOf(header, StringComparison.Ordinal);
        if (start < 0)
        {
            return data;
        }

        start += header.Length;
        var end = text.IndexOf(footer, start, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new FormatException("The PEM certificate has no end marker.");
        }

        return Convert.FromBase64String(text.Substring(start, end - start));
    }

    private static string ToHex(byte[] value) => BitConverter.ToString(value).Replace("-", string.Empty);
}
