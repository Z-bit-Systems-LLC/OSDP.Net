namespace OSDP.Net.Pairing;

/// <summary>
/// The successful outcome of a pairing exchange: the derived secure channel base key and the
/// authenticated peer identity.
/// </summary>
/// <remarks>
/// On a PD that uses <see cref="PairingTrustAnchor.ForUnverifiedACU"/>, the ACU has only proved that it
/// holds the private key of its certificate. The identity in the certificate is the ACU's own claim.
/// </remarks>
public sealed class PairingResult
{
    internal PairingResult(byte[] scbk, PairingCertificate peerCertificate)
    {
        Scbk = scbk;
        PeerCertificate = peerCertificate;
    }

    /// <summary>
    /// Gets the 32-byte secure channel base key derived from the exchange. Supply this to
    /// <c>AddDevice</c>/<c>DeviceConfiguration</c> with <c>SecureChannelVersion.OSDP3</c> to run the
    /// symmetric OSDP 3 handshake.
    /// </summary>
    public byte[] Scbk { get; }

    /// <summary>Gets the authenticated peer certificate.</summary>
    public PairingCertificate PeerCertificate { get; }

    /// <summary>Gets the authenticated peer device identity.</summary>
    public DeviceIdentity PeerIdentity => PeerCertificate.Subject;
}
