using System;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace OSDP.Net.Messages.SecureChannel;

/// <summary>
/// Abstract base class for OSDP 3 secure channel implementations.
/// Uses AES-256 GCM for authenticated encryption instead of AES-128 CBC.
/// </summary>
internal abstract class OSDP3MessageSecureChannel : IMessageSecureChannel
{
    private byte[] _lastTag = Array.Empty<byte>();

    /// <summary>
    /// Initializes a new OSDP 3 message secure channel.
    /// </summary>
    /// <param name="context">The OSDP 3 security context holding session state.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    protected OSDP3MessageSecureChannel(OSDP3SecurityContext context, ILoggerFactory loggerFactory = null)
    {
        OSDP3Context = context;
        Logger = loggerFactory?.CreateLogger(GetType());
    }

    /// <summary>
    /// The OSDP 3 security context.
    /// </summary>
    protected OSDP3SecurityContext OSDP3Context { get; }

    /// <summary>
    /// Optional logger instance.
    /// </summary>
    protected ILogger Logger { get; }

    /// <inheritdoc />
    public bool IsSecurityEstablished => OSDP3Context.IsSecurityEstablished;

    /// <inheritdoc />
    public bool IsInitialized => OSDP3Context.IsInitialized;

    /// <inheritdoc />
    public byte[] ServerRandomNumber => OSDP3Context.ServerRandomNumber;

    /// <inheritdoc />
    public byte[] ServerCryptogram => OSDP3Context.ServerCryptogram;

    /// <inheritdoc />
    public bool IsUsingDefaultKey => false;

    /// <inheritdoc />
    public bool IsOSDP3 => true;

    /// <inheritdoc />
    public int AuthenticationTagSize => 16;

    /// <inheritdoc />
    public void EncodePayload(byte[] payload, Span<byte> destination)
    {
        EncodePayload(payload, destination, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Encrypts the payload using AES-256 GCM with associated authenticated data (AAD).
    /// The AAD is typically the message header bytes (SOM through security block).
    /// </summary>
    /// <param name="payload">The plaintext to encrypt.</param>
    /// <param name="destination">The destination for ciphertext.</param>
    /// <param name="associatedData">The header bytes to authenticate but not encrypt.</param>
    public void EncodePayload(byte[] payload, Span<byte> destination, ReadOnlySpan<byte> associatedData)
    {
        if (!IsSecurityEstablished)
        {
            throw new SecureChannelRequired();
        }

        if (payload.Length == 0)
        {
            _lastTag = Array.Empty<byte>();
            return;
        }

        var nonce = OSDP3Context.ComputeNonce();
        var tag = new byte[16];
        OSDP3CryptoProvider.AesGcmEncrypt(OSDP3Context.SENC, nonce, payload,
            destination.Slice(0, payload.Length), tag, associatedData);
        _lastTag = tag;
        OSDP3Context.IncrementCounter();
    }

    /// <inheritdoc />
    public byte[] DecodePayload(byte[] payload)
    {
        return DecodePayload(payload, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Decrypts the payload using AES-256 GCM with associated authenticated data (AAD).
    /// The payload includes ciphertext followed by the 16-byte GCM tag.
    /// </summary>
    /// <param name="payload">The ciphertext + 16-byte tag.</param>
    /// <param name="associatedData">The header bytes that were authenticated.</param>
    /// <returns>The decrypted plaintext.</returns>
    public byte[] DecodePayload(byte[] payload, ReadOnlySpan<byte> associatedData)
    {
        if (!IsSecurityEstablished)
        {
            throw new SecureChannelRequired();
        }

        if (payload.Length == 0)
        {
            return Array.Empty<byte>();
        }

        // The last 16 bytes are the GCM tag
        var ciphertextLength = payload.Length - 16;
        var ciphertext = payload.AsSpan(0, ciphertextLength);
        var tag = payload.AsSpan(ciphertextLength, 16);

        var nonce = OSDP3Context.ComputeNonce();
        var plaintext = new byte[ciphertextLength];
        OSDP3CryptoProvider.AesGcmDecrypt(OSDP3Context.SENC, nonce, ciphertext, tag, plaintext, associatedData);
        OSDP3Context.IncrementCounter();
        _lastTag = tag.ToArray();
        return plaintext;
    }

    /// <summary>
    /// Decrypts a payload that may not be from the other side of this session, or may not be the next
    /// message in it. The message counter only moves on when it is.
    /// </summary>
    /// <param name="payload">The ciphertext + 16-byte tag.</param>
    /// <param name="associatedData">The header bytes that were authenticated.</param>
    /// <param name="plaintext">The decrypted command or reply code and its data.</param>
    /// <returns>False if the payload does not authenticate.</returns>
    internal bool TryDecodePayload(byte[] payload, ReadOnlySpan<byte> associatedData, out byte[] plaintext)
    {
        try
        {
            plaintext = DecodePayload(payload, associatedData);
            return true;
        }
        catch (CryptographicException)
        {
            plaintext = null;
            return false;
        }
    }

    /// <inheritdoc />
    public ReadOnlySpan<byte> GenerateMac(ReadOnlySpan<byte> message, bool isIncoming)
    {
        // For OSDP 3, the GCM tag serves as the MAC. It was computed during
        // the most recent EncodePayload or DecodePayload call.
        return _lastTag;
    }

    /// <inheritdoc />
    public void InitializeACU(byte[] clientRandomNumber, byte[] clientCryptogram)
    {
        throw new NotSupportedException("Use the OSDP 3-specific InitializeACU overload with cUID parameter.");
    }

    /// <summary>
    /// Initializes the ACU side of the OSDP 3 handshake.
    /// </summary>
    /// <param name="clientRandomNumber">The 16-byte client random number (RndB).</param>
    /// <param name="clientCryptogram">The 32-byte client cryptogram.</param>
    /// <param name="cUID">The 8-byte client unique identifier.</param>
    public void InitializeACU(byte[] clientRandomNumber, byte[] clientCryptogram, byte[] cUID)
    {
        OSDP3Context.InitializeACU(clientRandomNumber, clientCryptogram, cUID);
    }

    /// <inheritdoc />
    public void ResetSecureChannelSession() => OSDP3Context.Reset();

    /// <inheritdoc />
    public void Establish(byte[] rmac)
    {
        // OSDP 3 does not use RMAC; delegate to parameterless Establish
        Establish();
    }

    /// <inheritdoc />
    public void Establish() => OSDP3Context.Establish();

    /// <inheritdoc />
    public ReadOnlySpan<byte> PadTheData(ReadOnlySpan<byte> payload)
    {
        // GCM handles arbitrary-length plaintext; no padding needed
        return payload;
    }
}
