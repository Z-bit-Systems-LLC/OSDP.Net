
using System;
using System.Collections.Generic;
using System.Linq;
using OSDP.Net.Messages.SecureChannel;

namespace OSDP.Net.Messages
{
    /// <summary>
    /// Represents a message that was received from the wire. It extends base Message
    /// class with extra properties/methods that specifically indicate the parsing and
    /// validation of incoming raw bytes.
    /// </summary>
    public class IncomingMessage : Message
    {
        private const ushort MessageHeaderSize = 6;
        private readonly byte[] _originalMessage;

        /// <summary>
        /// Creates a new instance of IncomingMessage class
        /// </summary>
        /// <param name="data">Raw byte data received from the wire</param>
        /// <param name="channel">Message channel context</param>
        public IncomingMessage(ReadOnlySpan<byte> data, IMessageSecureChannel channel)
            : this(data, channel, IsCheckCharacterCorrect(data))
        {
        }

        internal IncomingMessage(ReadOnlySpan<byte> data, IMessageSecureChannel channel, bool isDataCorrect)
        {
            IsUsingDefaultKey = channel.IsUsingDefaultKey;
            IsOSDP3 = channel.IsOSDP3;

            // TODO: way too much copying in this code, simplify it.
            _originalMessage = data.ToArray();

            Address = (byte)(data[1] & AddressMask);
            MessageType = data[1] < 0x80 ? MessageType.Command : MessageType.Reply;
            Sequence = (byte)(data[4] & 0x03);
            IsUsingCrc = Convert.ToBoolean(data[4] & 0x04);
            IsDataCorrect = isDataCorrect;

            // Line noise can change any byte of a frame that failed its check characters, including the
            // security block length that the rest of the frame is sliced by. Only the header is read from
            // one that no longer fits together, so the PD can still NAK it and tracing can still show it.
            if (!isDataCorrect && !IsWellFormed(data))
            {
                Payload = [];
                IsPayloadDecrypted = false;
                return;
            }

            ushort replyMessageFooterSize = (ushort)(IsUsingCrc ? 2 : 1);
            bool isSecureControlBlockPresent = Convert.ToBoolean(data[4] & 0x08);
            byte secureBlockSize = (byte)(isSecureControlBlockPresent ? data[5] : 0);
            SecurityBlockType = (byte)(isSecureControlBlockPresent ? data[6] : 0);

            if (isSecureControlBlockPresent)
            {
                SecureBlockData = data.Slice(MessageHeaderSize + 1, secureBlockSize - 2).ToArray();
            }

            // OSDP 3 established messages: command/reply byte is encrypted inside the ciphertext
            bool isOSDP3Established = channel.IsOSDP3 && HasSecureData && channel.IsSecurityEstablished;
            if (isOSDP3Established)
            {
                // OSDP 3: no clear Type byte in header; ciphertext starts right after SCB
                const int headerSize = 5; // SOM + ADDR + LEN(2) + CTRL
                int ciphertextWithTagStart = headerSize + secureBlockSize;
                int ciphertextWithTagLength = data.Length - ciphertextWithTagStart - replyMessageFooterSize;

                // The check characters are verified before the GCM tag, which is checked as the payload is
                // decrypted. A damaged frame could not be authenticated, so it is not decrypted.
                // Pass header bytes as AAD (Associated Authenticated Data) for GCM
                if (IsDataCorrect && ciphertextWithTagLength > channel.AuthenticationTagSize &&
                    ((OSDP3MessageSecureChannel)channel).TryDecodePayload(
                        data.Slice(ciphertextWithTagStart, ciphertextWithTagLength).ToArray(),
                        data.Slice(0, ciphertextWithTagStart), out var decrypted))
                {
                    // Store the GCM tag for reference
                    Mac = data.Slice(ciphertextWithTagStart + ciphertextWithTagLength - channel.AuthenticationTagSize,
                        channel.AuthenticationTagSize).ToArray();

                    Type = decrypted[0];
                    Payload = decrypted.Length > 1
                        ? decrypted.AsSpan(1).ToArray()
                        : Array.Empty<byte>();

                    // GCM validates integrity during decryption; if we get here, it's valid
                    IsValidMac = true;
                }
                else
                {
                    Payload = [];
                    IsPayloadDecrypted = false;
                    IsValidMac = false;
                }
            }
            else
            {
                // OSDP 2 / non-secure / handshake: original parsing logic
                int messageLength = data.Length - (IsUsingCrc ? 6 : 5);
                if (isSecureControlBlockPresent)
                {
                    Mac = data.Slice(messageLength, MacSize).ToArray();
                }

                Type = data[MsgTypeIndex + secureBlockSize];

                Payload = data.Slice(MessageHeaderSize + secureBlockSize, data.Length -
                    MessageHeaderSize - secureBlockSize - replyMessageFooterSize -
                    (IsSecureMessage ? MacSize : 0)).ToArray();

                // The check characters are verified before the MAC, and both before the payload is decrypted
                if (IsSecureMessage)
                {
                    // An OSDP 3 session only has encrypted messages, which are handled above. Any other has no
                    // tag that can be checked, so it could be from anyone on the line.
                    if (channel.IsSecurityEstablished && IsDataCorrect && !channel.IsOSDP3)
                    {
                        var mac = channel.GenerateMac(data.Slice(0, messageLength).ToArray(), true);
                        IsValidMac = !IsSecureMessage || mac.Slice(0, MacSize).SequenceEqual(Mac?.ToArray());
                    }
                    else
                    {
                        IsValidMac = false;
                    }
                }
                else
                {
                    IsValidMac = true;
                }

                if (Payload.Length > 0 && HasSecureData)
                {
                    if (channel.IsSecurityEstablished && IsDataCorrect && IsValidMac)
                    {
                        var paddedPayload = channel.DecodePayload(Payload);
                        var lastByteIdx = Payload.Length;
                        while (lastByteIdx > 0 && paddedPayload[--lastByteIdx] != FirstPaddingByte)
                        {
                        }

                        // lastByteIdx now indexes the 0x80 pad marker. Index 0 is valid: it means the
                        // command carried an empty payload (e.g. an encrypted osdp_LSTAT), so the whole
                        // decrypted block is just the padding marker. Only a block with no 0x80 at all
                        // is genuinely malformed.
                        if (paddedPayload[lastByteIdx] != FirstPaddingByte)
                            throw new Exception("The encrypted payload is missing a padding byte");

                        Payload = paddedPayload.AsSpan().Slice(0, lastByteIdx).ToArray();
                    }
                    else
                    {
                        IsPayloadDecrypted = false;
                    }
                }
            }
        }

        /// <summary>
        /// The shortest frame there can be: SOM, ADDR, LEN_LSB, LEN_MSB, CTRL, the command or reply code and
        /// a checksum.
        /// </summary>
        internal const int MinimumMessageLength = 7;

        internal static bool IsCheckCharacterCorrect(ReadOnlySpan<byte> data)
        {
            if (data.Length < MinimumMessageLength || data.Length != ConvertBytesToUnsignedShort(data.Slice(2, 2)))
                return false;

            bool isUsingCrc = Convert.ToBoolean(data[4] & 0x04);
            if (isUsingCrc)
            {
                return data.Length >= 8 && CalculateCrc(data.Slice(0, data.Length - 2)) ==
                    ConvertBytesToUnsignedShort(data.Slice(data.Length - 2, 2));
            }

            return CalculateChecksum(data.Slice(0, data.Length - 1).ToArray()) == data[data.Length - 1];
        }

        /// <summary>
        /// Whether the security block, MAC and check characters that the control byte declares all fit in
        /// the frame, so that it can be sliced into its fields.
        /// </summary>
        private static bool IsWellFormed(ReadOnlySpan<byte> data)
        {
            if (data.Length < MinimumMessageLength) return false;

            int checkCharactersSize = Convert.ToBoolean(data[4] & 0x04) ? 2 : 1;
            int securityBlockSize = 0;
            int macSize = 0;
            if (Convert.ToBoolean(data[4] & 0x08))
            {
                securityBlockSize = data[5];

                // The block holds at least its own length and type bytes
                if (securityBlockSize < 2) return false;

                if (SecureSessionMessages.Contains(data[6])) macSize = MacSize;
            }

            return MessageHeaderSize + securityBlockSize + macSize + checkCharactersSize <= data.Length;
        }

        /// <summary>
        /// If true, the message has a CRC suffix; otherwise it has a checksum
        /// </summary>
        public bool IsUsingCrc { get; }

        /// <summary>
        /// Command/reply code of the message
        /// </summary>
        public byte Type { get; }

        /// <summary>
        /// Message sequence number
        /// </summary>
        public byte Sequence { get; }

        internal Control ControlBlock => new(Sequence, IsUsingCrc, IsSecureMessage);

        /// <summary>
        /// Indicates if the message was sent via an established secure channel
        /// </summary>
        public bool IsSecureMessage => SecureSessionMessages.Contains(SecurityBlockType) && IsDataSecure;

        /// <summary>
        /// Indicates whether the message was parsed using the OSDP 3 secure channel (AES-256 GCM).
        /// </summary>
        public bool IsOSDP3 { get; }

        /// <summary>
        /// Indicates if the message has a valid MAC signature which was validated via
        /// local message channel context
        /// </summary>
        public bool IsValidMac { get; }

        /// <summary>
        /// Gets whether the incoming message is using the default key.
        /// </summary>
        /// <remarks>
        /// The IsUsingDefaultKey property is a boolean value that indicates whether the incoming message is using the default key.
        /// This property is true if the incoming message is using the default key; otherwise, false.
        /// The default key is a pre-configured key that is used for cryptographic operations.
        /// </remarks>
        public bool IsUsingDefaultKey { get; internal set; }

        /// <summary>
        /// Determines whether the incoming message has secure data.
        /// </summary>
        /// <remarks>
        /// The HasSecureData property is used to check if the incoming message has secure data.
        /// </remarks>
        /// <value>
        /// <c>true</c> if the incoming message has secure data; otherwise, <c>false</c>.
        /// </value>
        public bool HasSecureData =>
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.CommandMessageWithDataSecurity ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.ReplyMessageWithDataSecurity ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.CommandMessageWithDataSecurityOSDP3 ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.ReplyMessageWithDataSecurityOSDP3;

        /// <summary>
        /// Indicates whether the payload was successfully decrypted.
        /// </summary>
        /// <remarks>
        /// When <c>true</c>, the <see cref="Payload"/> contains decrypted data that can be parsed.
        /// When <c>false</c>, the payload is still encrypted because the secure channel was not established,
        /// the required key was not available, or the frame failed its check characters or MAC. It is also
        /// <c>false</c> for a frame too damaged to find its payload in, whose <see cref="Payload"/> is empty.
        /// </remarks>
        public bool IsPayloadDecrypted { get; private set; } = true;

        /// <summary>
        /// Returns the raw message payload
        /// </summary>
        public byte[] Payload { get; }

        /// <summary>
        /// Original byte data which includes the header, security control block, payload, 
        /// MAC and CRC/Checksum suffix
        /// </summary>
        public ReadOnlySpan<byte> OriginalMessageData => _originalMessage;

        /// <summary>
        /// Type of the security block, if there is one
        /// </summary>
        public byte SecurityBlockType { get; }

        /// <summary>
        /// Raw security block bytes
        /// </summary>
        public byte[] SecureBlockData { get; }

        /// <inheritdoc/>
        protected override ReadOnlySpan<byte> Data() => Payload.ToArray();

        private bool IsDataSecure => Payload == null || Payload.Length == 0 ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.ReplyMessageWithDataSecurity ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.CommandMessageWithDataSecurity ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.ReplyMessageWithDataSecurityOSDP3 ||
            SecurityBlockType == (byte)SecureChannel.SecurityBlockType.CommandMessageWithDataSecurityOSDP3;

        private IEnumerable<byte> Mac { get; }

        /// <summary>
        /// Gets a value indicating whether the data in the incoming message is correct.
        /// </summary>
        /// <returns>true if the data is correct; otherwise, false.</returns>
        public bool IsDataCorrect { get; }

        private static IEnumerable<byte> SecureSessionMessages => new[]
        {
            (byte)SecureChannel.SecurityBlockType.CommandMessageWithNoDataSecurity,
            (byte)SecureChannel.SecurityBlockType.ReplyMessageWithNoDataSecurity,
            (byte)SecureChannel.SecurityBlockType.CommandMessageWithDataSecurity,
            (byte)SecureChannel.SecurityBlockType.ReplyMessageWithDataSecurity,
            (byte)SecureChannel.SecurityBlockType.CommandMessageWithNoDataSecurityOSDP3,
            (byte)SecureChannel.SecurityBlockType.ReplyMessageWithNoDataSecurityOSDP3,
            (byte)SecureChannel.SecurityBlockType.CommandMessageWithDataSecurityOSDP3,
            (byte)SecureChannel.SecurityBlockType.ReplyMessageWithDataSecurityOSDP3,
        };

        /// <summary>
        /// Checks whether the secure cryptogram has been accepted.
        /// </summary>
        /// <remarks>
        /// Per the OSDP spec (section D.1.3.4), the osdp_RMAC_I (SCS_14) security block data byte is 0x01
        /// when the PD accepted the ACU's server cryptogram and the secure channel is established.
        /// </remarks>
        /// <returns>Returns true if the secure cryptogram has been accepted; otherwise, false. A message without
        /// that data byte does not accept it.</returns>
        public bool SecureCryptogramHasBeenAccepted() => SecureBlockData is { Length: > 0 } && SecureBlockData[0] is 0x01 or 0x02;
    }
}
