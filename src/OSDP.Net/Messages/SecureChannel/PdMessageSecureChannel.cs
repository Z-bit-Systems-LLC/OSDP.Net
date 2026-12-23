using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OSDP.Net.Connections;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Utilities;

namespace OSDP.Net.Messages.SecureChannel
{
    /// <summary>
    /// Message channel which represents the Periphery Device (PD) side of the OSDP 
    /// communications (i.e., OSDP commands are received and replies are sent out)
    /// </summary>
    internal class PdMessageSecureChannelBase : MessageSecureChannel
    {
        /// <summary>
        /// Initializes a new instance of the PDMessageChannel
        /// </summary>
        /// <param name="context">Optional security context state to be used by the channel. If one 
        /// is not provided, a new default instance of the context will be created internally. This is
        /// useful when more than one channel has a need to share the same security state (i.e., in
        /// cases of implementing a spy that analyzes traffic flow through the two inbound and outbound
        /// channels</param>
        /// <param name="loggerFactory">Optional logger factory from which a logger object for the
        /// message channel will be acquired</param>
        public PdMessageSecureChannelBase(SecurityContext context = null, ILoggerFactory loggerFactory = null)
            : base(context, loggerFactory) { }

        /// <inheritdoc />
        public override void EncodePayload(byte[] payload, Span<byte> destination) =>
            EncodePayload(payload, Context.CMac, destination);

        /// <inheritdoc />
        public override byte[] DecodePayload(byte[] payload) => DecodePayload(payload, Context.RMac);

        /// <inheritdoc />
        public override ReadOnlySpan<byte> GenerateMac(ReadOnlySpan<byte> message, bool isIncoming) =>
            isIncoming ? GenerateCommandMac(message) : GenerateReplyMac(message);
    }

    internal class PdMessageSecureChannel(
        IOsdpConnection connection,
        SecurityContext context = null,
        ILoggerFactory loggerFactory = null)
        : PdMessageSecureChannelBase(context, loggerFactory)
    {
        private byte[] _expectedServerCryptogram;
        private byte[] _securityKey;
        private readonly byte[] _clientUID;
        private readonly ReceivedCommandSequence _commandSequence = new();

        // When the last byte of the current command finished arriving, used to time the idle line
        // delay owed before the reply may drive the channel.
        private long _commandReceivedTimestamp;

        public PdMessageSecureChannel(IOsdpConnection connection, byte[] securityKey, byte[] clientUID, ILoggerFactory loggerFactory = null)
            : this(connection, context: null, loggerFactory)
        {
            _securityKey = securityKey;

            if (clientUID == null)
            {
                throw new ArgumentNullException(nameof(clientUID));
            }
            if (clientUID.Length != 8)
            {
                throw new ArgumentException("Client UID must be exactly 8 bytes", nameof(clientUID));
            }
            _clientUID = clientUID;
        }

        public byte Address { get; set; }

        public SecurityMode SecurityMode { get; set; } = SecurityMode.Unsecured;

        public CommandType[] AllowUnsecured { get; set; } = [];

        /// <summary>
        /// Gets the key the device has now, which an osdp_KEYSET on another connection to it can have replaced
        /// since this connection was opened. When not set, the key only changes on this connection.
        /// </summary>
        public Func<byte[]> GetDeviceKey { get; set; }

        /// <summary>
        /// Idle line time observed after a command before the reply may drive the channel, derived
        /// from the connection's line rate per OSDP v2.2.2 subclause 5.7.
        /// </summary>
        private TimeSpan ReplyIdleLineDelay => LineTiming.IdleLine(connection.BaudRate);

        /// <summary>
        /// Reads frames until one arrives that this PD's device has to handle, answering the secure channel
        /// handshake, repeated commands and commands out of sequence itself on the way.
        /// </summary>
        /// <remarks>
        /// Frames that are skipped loop round rather than nest a call: a PD sharing a line reads every frame
        /// for the other PDs on it, and frames already received are read without waiting.
        /// </remarks>
        public async Task<IncomingMessage> ReadNextCommand(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                var rawCommand = await ReadFrame(connection, Logger, cancellationToken).ConfigureAwait(false);
                if (rawCommand == null) return null;

                // Stamped before any parsing so the idle line delay is measured from the wire, not from
                // however long this PD's handlers take.
                _commandReceivedTimestamp = Stopwatch.GetTimestamp();

                // Frames for other PDs are ignored, including frames with a bad check byte
                if (!IsAddressedToThisPd(rawCommand[1]))
                {
                    continue;
                }

                bool isDataCorrect = IncomingMessage.IsCheckCharacterCorrect(rawCommand);

                // Checked on the raw bytes: parsing a secure command runs it through the MAC chain, which the
                // first copy of the command has already moved on
                if (isDataCorrect && _commandSequence.TryGetReplyToRepeat(rawCommand, out var lastReply))
                {
                    Logger?.LogDebug("Received the last command again, resending the reply to it: {Data}",
                        BitConverter.ToString(lastReply));
                    await WriteWhenLineIsIdle(lastReply).ConfigureAwait(false);
                    continue;
                }

                // Before parsing, which checks the command against the session that a new key ends
                UseKeySetOnAnotherConnection();

                var command = new IncomingMessage(rawCommand.AsSpan(), this, isDataCorrect);

                if (command.Type != (byte)CommandType.Poll)
                {
                    Logger?.LogInformation("Received Command: {CommandType}", Enum.GetName(typeof(CommandType), command.Type));
                    Logger?.LogDebug("Incoming: {Data}", BitConverter.ToString(rawCommand));
                }

                if (!await HandleCommand(command, rawCommand).ConfigureAwait(false))
                {
                    return command;
                }
            }
        }

        /// <summary>
        /// Reads the next whole frame on the line, whichever PD it is for. One that stops partway, or has a
        /// length that no frame has, is dropped to look for the next start of message (OSDP v2.2.2 subclause 5.8).
        /// </summary>
        /// <returns>The frame from its start of message on, or null if none starts before the timeout.</returns>
        internal static async Task<byte[]> ReadFrame(IOsdpConnection connection, ILogger logger,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                var buffer = new Collection<byte>();

                if (!await Bus.WaitForStartOfMessage(connection, buffer, TimeSpan.FromSeconds(8), cancellationToken)
                        .ConfigureAwait(false))
                {
                    return null;
                }

                if (!await Bus.WaitForMessageLength(connection, buffer, cancellationToken,
                        LineTiming.InterCharacterTimeout).ConfigureAwait(false))
                {
                    logger?.LogDebug("Discarded a frame that stopped after {Count} bytes", buffer.Count);
                    continue;
                }

                // A length too short to hold a header and check character can only come from line noise
                ushort length = Bus.ExtractMessageLength(buffer);
                if (length < IncomingMessage.MinimumMessageLength)
                {
                    logger?.LogDebug("Discarded a frame with a length of {Length}", length);
                    continue;
                }

                if (!await Bus.WaitForRestOfMessage(connection, buffer, length, cancellationToken,
                        LineTiming.InterCharacterTimeout).ConfigureAwait(false))
                {
                    logger?.LogDebug("Discarded a frame that stopped after {Count} of {Length} bytes", buffer.Count,
                        length);
                    continue;
                }

                return buffer.ToArray();
            }
        }

        /// <summary>
        /// Checks the address field of a frame against this PD's address and the broadcast address 0x7F. The
        /// field is compared whole, so a reply, which carries the replying PD's address with the reply flag
        /// 0x80 set, never matches (OSDP v2.2.2 subclause 5.9, Table 1).
        /// </summary>
        private bool IsAddressedToThisPd(byte addressField) =>
            addressField == Address ||
            (addressField == ControlPanel.ConfigurationAddress && !SharesLineWithOtherPds);

        /// <summary>
        /// While other PDs read the same line, none of them answers the broadcast address, which assumes a
        /// single PD (OSDP v2.2.2 subclause 5.4). Their replies would collide.
        /// </summary>
        private bool SharesLineWithOtherPds =>
            connection is SharedOsdpConnection { SharesLineWithOtherDevices: true };

        internal async Task SendReply(OutgoingReply reply, bool sendUnsecured = false)
        {
            if (reply.Command.Type == (byte)CommandType.KeySet && reply.Code == (byte)ReplyType.Ack)
            {
                HandleKeySetUpdate(reply);
            }

            var replyBuffer = reply.BuildMessage(sendUnsecured ? null : this);

            // A PD that answers osdp_BUSY has not processed the command, so the ACU repeats it to have it
            // processed rather than to get the same reply again (OSDP v2.2.2 subclause 7.19)
            if (reply.Code != (byte)ReplyType.Busy)
            {
                _commandSequence.ReplySent(replyBuffer);
            }

            await WriteReply(reply, replyBuffer).ConfigureAwait(false);
        }

        private Task WriteReply(OutgoingReply reply, byte[] replyBuffer)
        {
            if (reply.Command.Type != (byte)CommandType.Poll)
            {
                Logger?.LogInformation("Sending Reply: {Reply}", Enum.GetName(typeof(ReplyType), reply.PayloadData.Code));
                Logger?.LogDebug("Outgoing: {Data}", BitConverter.ToString(replyBuffer));
            }

            return WriteWhenLineIsIdle(replyBuffer);
        }

        /// <summary>
        /// The line must be seen idle for two character times before this PD may drive it, or the ACU's
        /// transceiver may still be turning around when the reply's first bytes land.
        /// </summary>
        private async Task WriteWhenLineIsIdle(byte[] replyBuffer)
        {
            await LineTiming.WaitAsync(ReplyIdleLineDelay, _commandReceivedTimestamp)
                .ConfigureAwait(false);

            await connection.WriteAsync(replyBuffer).ConfigureAwait(false);
        }

        private async Task<bool> HandleCommand(IncomingMessage command, byte[] rawCommand)
        {
            if (!command.IsDataCorrect)
            {
                await RejectCommand(command, ErrorCode.BadChecksumOrCrc).ConfigureAwait(false);
                return true;
            }

            if (!_commandSequence.IsExpected(command.Sequence))
            {
                Logger?.LogWarning("Received a command with unexpected sequence number {Sequence}", command.Sequence);
                await RejectCommand(command, ErrorCode.UnexpectedSequenceNumber).ConfigureAwait(false);
                return true;
            }

            _commandSequence.CommandAccepted(rawCommand);

            DropStaleSecureSessionOnConnectionRestart(command);

            var reply = (command.IsValidMac, (CommandType)command.Type) switch
            {
                (false, _) => HandleInvalidMac(),
                (true, CommandType.SessionChallenge) => HandleSessionChallenge(command),
                (true, CommandType.ServerCryptogram) => HandleSCrypt(command),
                _ => ValidateCommandSecurity(command)
            };

            if (reply == null) return false;

            // If we return NAK from here, it is generally because command didn't pass secure channel validation
            // in this case we can only send the reply unsecured
            await SendReply(new OutgoingReply(command, reply), reply.Code == (byte)ReplyType.Nak);

            // Only once the server cryptogram has been accepted. A rejected one leaves the handshake failed
            // until the ACU starts a new one (OSDP v2.2.2 Annex D.1.3.4).
            if (reply.Code == (byte)ReplyType.InitialRMac)
            {
                Context.IsSecurityEstablished = true;
            }

            return true;
        }

        /// <summary>
        /// A clear-text command with sequence number 0 means the ACU is (re)starting the connection,
        /// so any established secure channel session is stale and must be dropped. This lets the ACU
        /// drive re-establishment (e.g. after osdp_KEYSET) - discovery commands like osdp_CAP are then
        /// answered in the clear until the new secure channel is set up, rather than the PD resetting
        /// the session off the back of the osdp_KEYSET itself.
        /// </summary>
        internal void DropStaleSecureSessionOnConnectionRestart(IncomingMessage command)
        {
            if (command.Sequence == 0 && !command.IsSecureMessage && IsSecurityEstablished)
            {
                ResetSecureChannelSession();
            }
        }

        /// <summary>
        /// Answers a command that this PD does not process, because its check characters are wrong or it is
        /// out of sequence, with an unencrypted osdp_NAK (OSDP v2.2.2 Table 2, SQN and CKSUM/CRC_LSB).
        /// </summary>
        /// <remarks>
        /// In a secure channel session, the NAK is sent on SQN zero to end the session, and this PD drops
        /// its own so that both sides start a new one. Annex D.6 allows this for bad check characters, and
        /// Table 2 for any problem that needs the sequence and the session reset.
        /// The NAK is not kept as the last reply. If the ACU goes on to repeat the last command that was
        /// processed, it still gets the reply to that command.
        /// </remarks>
        private Task RejectCommand(IncomingMessage command, ErrorCode errorCode)
        {
            var nak = new Nak(errorCode);
            var reply = new OutgoingReply(command, nak);

            if (IsSecurityEstablished)
            {
                ResetSecureChannelSession();
                _commandSequence.Restart();
                reply = new OutgoingReply(command,
                    new Control(0, command.IsUsingCrc, hasSecurityControlBlock: false), nak);
            }

            return WriteReply(reply, reply.BuildMessage(null));
        }

        private PayloadData HandleInvalidMac()
        {
            return new Nak(ErrorCode.CommunicationSecurityNotMet);
        }

        /// <summary>
        /// Default handler for the SessionChallenge message received on the channel
        /// </summary>
        /// <param name="command">Incoming command of type SessionChallenge</param>
        /// <returns>A message representing a reply to the SessionChallenge</returns>
        protected PayloadData HandleSessionChallenge(IncomingMessage command)
        {
            // Per Section D.1.3
            bool useDefaultKey = command.SecureBlockData[0] == 0;
            bool pdHasDefaultKey = _securityKey.SequenceEqual(SecurityContext.DefaultKey);

            if (useDefaultKey && !pdHasDefaultKey)
            {
                // ACU requests SCBK-D, but PD has a non-default key configured
                return new Nak(ErrorCode.DoesNotSupportSecurityBlock);
            }

            if (!useDefaultKey && pdHasDefaultKey)
            {
                // ACU requests a SCBK, but PD only has a default key configured
                return new Nak(ErrorCode.DoesNotSupportSecurityBlock);
            }

            Context.Reset(_securityKey);

            // generate a set of session keys: S-ENC, S-MAC1, S-MAC2 using command.Payload (which is RND.A)
            using var crypto = Context.CreateCypher(true);
            byte[] rndA = command.Payload;

            // TODO: we should validate payload and SCB type

            Context.Enc = SecurityContext.GenerateKey(crypto, [0x01, 0x82, rndA[0], rndA[1], rndA[2], rndA[3], rndA[4], rndA[5]
            ]);
            Context.SMac1 = SecurityContext.GenerateKey(crypto, [0x01, 0x01, rndA[0], rndA[1], rndA[2], rndA[3], rndA[4], rndA[5]
            ]);
            Context.SMac2 = SecurityContext.GenerateKey(crypto, [0x01, 0x02, rndA[0], rndA[1], rndA[2], rndA[3], rndA[4], rndA[5]
            ]);

            // Client UID is vendor code (3 bytes) + serial number (4 bytes) + padding (1 byte).
            // See OSDP specification and GitHub issue #191.
            byte[] cUID = _clientUID;
            byte[] rndB = new byte[8];

            SecureRandomNumber.Fill(rndB);
            crypto.Key = Context.Enc;
            var clientCryptogram = SecurityContext.GenerateKey(crypto, rndA, rndB);
            _expectedServerCryptogram = SecurityContext.GenerateKey(crypto, rndB, rndA);

            // reply with osdp_CCRYPT, returning PD's ID (cUID), its random number and the client cryptogram
            return new ChallengeResponse(cUID, rndB, clientCryptogram, useDefaultKey);
        }
        
        /// <summary>
        /// Default handler to the SCrypt command received on the channel
        /// </summary>
        /// <param name="command">An incoming message representing SCrypt command</param>
        /// <returns>Reply to the SCrypt command</returns>
        protected PayloadData HandleSCrypt(IncomingMessage command)
        {
            var serverCryptogram = command.Payload;

            // Good for one attempt. The same cryptogram gives the same keys and initial R-MAC again, so accepting
            // it twice would let anyone who recorded a session have its commands carried out again.
            var expectedServerCryptogram = _expectedServerCryptogram;
            _expectedServerCryptogram = null;

            if (command.SecurityBlockType != (byte)SecurityBlockType.SecureConnectionSequenceStep3)
            {
                Logger?.LogWarning("Received unexpected security block type: {SecurityBlockType}",
                    command.SecurityBlockType);
            }
            else if (expectedServerCryptogram == null)
            {
                Logger?.LogWarning("Received a server cryptogram without a session challenge before it");
            }
            else if (!serverCryptogram.SequenceEqual(expectedServerCryptogram))
            {
                Logger?.LogWarning("Received unexpected server cryptogram!");
            }
            else if (IsSecurityEstablished)
            {
                Logger?.LogWarning("Secure channel already established. Why did we get another SCrypt??");
            }
            else
            {
                var crypto = Context.CreateCypher(true, Context.SMac1);
                Context.RMac = SecurityContext.GenerateKey(crypto, serverCryptogram);
                crypto.Key = Context.SMac2;
                Context.RMac = SecurityContext.GenerateKey(crypto, Context.RMac);

                return new InitialRMac(Context.RMac, true);
            }

            return new Nak(ErrorCode.DoesNotSupportSecurityBlock);
        }

        private PayloadData ValidateCommandSecurity(IncomingMessage command)
        {
            if (IsSecurityEstablished)
            {
                return command.IsSecureMessage ? null : new Nak(ErrorCode.CommunicationSecurityNotMet);
            }
            else if (SecurityMode != SecurityMode.FullSecurity)
            {
                return null;
            }
            else 
            {
                return AllowUnsecured.Contains((CommandType)command.Type) ?
                    null : new Nak(ErrorCode.CommunicationSecurityNotMet);
            }
        }

        private void HandleKeySetUpdate(OutgoingReply reply)
        {
            var keySetPayload = EncryptionKeyConfiguration.ParseData(reply.Command.Payload);

            InstallKey(keySetPayload.KeyData);
        }

        /// <summary>
        /// Takes up a key that an osdp_KEYSET on another connection to the device installed. The session on
        /// this connection, or a handshake partway through, is based on the replaced key, so it ends.
        /// </summary>
        private void UseKeySetOnAnotherConnection()
        {
            var deviceKey = GetDeviceKey?.Invoke();
            if (deviceKey == null || (_securityKey != null && deviceKey.SequenceEqual(_securityKey))) return;

            Logger?.LogInformation("The device was given a new key on another connection");
            ResetSecureChannelSession();
            _expectedServerCryptogram = null;
            InstallKey(deviceKey);
        }

        private void InstallKey(byte[] securityKey)
        {
            _securityKey = securityKey;

            // The PD now holds a key of its own, so install mode ends here and not at the next connection
            // (OSDP v2.2.2 Annex D.7). Left in install mode, this connection would go on accepting any command
            // in the clear, another osdp_KEYSET included, whenever no session is established, and one
            // clear-text frame with sequence number 0 drops the session.
            if (SecurityMode == SecurityMode.InstallMode &&
                !_securityKey.SequenceEqual(SecurityContext.DefaultKey))
            {
                SecurityMode = SecurityMode.FullSecurity;
            }
        }
    }

    internal enum SecurityMode
    {
        Unsecured,
        InstallMode,
        FullSecurity
    }
}
