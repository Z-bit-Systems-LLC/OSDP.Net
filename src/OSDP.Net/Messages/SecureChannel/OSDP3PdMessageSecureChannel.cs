using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OSDP.Net.Connections;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Utilities;

namespace OSDP.Net.Messages.SecureChannel;

/// <summary>
/// OSDP 3 base secure channel for PD side (encrypt replies, decrypt commands).
/// </summary>
internal class OSDP3PdMessageSecureChannelBase : OSDP3MessageSecureChannel
{
    /// <summary>
    /// Initializes a new OSDP 3 PD base message secure channel.
    /// </summary>
    /// <param name="context">The OSDP 3 security context.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public OSDP3PdMessageSecureChannelBase(OSDP3SecurityContext context, ILoggerFactory loggerFactory = null)
        : base(context, loggerFactory)
    {
    }
}

/// <summary>
/// OSDP 3 PD secure channel with full handshake handling.
/// </summary>
internal class OSDP3PdMessageSecureChannel : OSDP3PdMessageSecureChannelBase
{
    private readonly IOsdpConnection _connection;
    private readonly byte[] _clientUID;
    private readonly ReceivedCommandSequence _commandSequence = new();
    // The key for the next session. osdp_KEYSET changes it without ending the current session.
    private byte[] _securityKey;
    private byte[] _expectedServerCryptogram;

    // When the last byte of the current command finished arriving, used to time the idle line delay owed
    // before the reply may drive the channel
    private long _commandReceivedTimestamp;

    /// <summary>
    /// Initializes a new OSDP 3 PD message secure channel.
    /// </summary>
    /// <param name="connection">The OSDP connection.</param>
    /// <param name="securityKey">The 32-byte SCBK.</param>
    /// <param name="clientUID">The 8-byte client unique identifier.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public OSDP3PdMessageSecureChannel(
        IOsdpConnection connection,
        byte[] securityKey,
        byte[] clientUID,
        ILoggerFactory loggerFactory = null)
        : base(new OSDP3SecurityContext(securityKey), loggerFactory)
    {
        _connection = connection;
        _securityKey = securityKey ?? throw new ArgumentNullException(nameof(securityKey));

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

    /// <summary>
    /// The device address.
    /// </summary>
    public byte Address { get; set; }

    /// <summary>
    /// The security mode for this channel.
    /// </summary>
    public SecurityMode SecurityMode { get; set; } = SecurityMode.Unsecured;

    /// <summary>
    /// Activates a pairing-derived SCBK on this running channel and switches it to full security.
    /// The next OSDP 3 handshake will use the paired key, so no reconnect is required after pairing.
    /// Call this only after the pairing Result reply has been sent.
    /// </summary>
    /// <param name="scbk">The 32-byte pairing-derived secure channel base key.</param>
    public void ActivatePairedKey(byte[] scbk)
    {
        _securityKey = scbk;
        OSDP3Context.UpdateBaseKey(scbk);
        SecurityMode = SecurityMode.FullSecurity;
    }

    /// <summary>
    /// Commands allowed without secure channel.
    /// </summary>
    public CommandType[] AllowUnsecured { get; set; } = Array.Empty<CommandType>();

    /// <summary>
    /// Gets the key the device has now, which an osdp_KEYSET or pairing on another connection to it can have
    /// replaced since this connection was opened. When not set, the key only changes on this connection.
    /// </summary>
    public Func<byte[]> GetDeviceKey { get; set; }

    /// <summary>
    /// Gets whether the device requires security now. Pairing on another connection turns that on.
    /// </summary>
    public Func<bool> IsSecurityRequired { get; set; }

    /// <summary>
    /// Reads the next command from the ACU, answering OSDP 3 handshake messages, repeated commands and
    /// commands that the PD has to turn down itself on the way.
    /// </summary>
    /// <remarks>
    /// Skipped frames loop round rather than nest a call, as in <see cref="PdMessageSecureChannel"/>. A PD
    /// sharing a line reads every frame for the other PDs on it.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The next user command, or null on timeout.</returns>
    public async Task<IncomingMessage> ReadNextCommand(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var rawCommand = await PdMessageSecureChannel.ReadFrame(_connection, Logger, cancellationToken)
                .ConfigureAwait(false);
            if (rawCommand == null) return null;

            _commandReceivedTimestamp = Stopwatch.GetTimestamp();

            // Checked before parsing, because parsing decrypts the frame and one encrypted for another PD
            // fails to authenticate with this PD's session key
            if (!PdMessageSecureChannel.IsAddressedTo(Address, rawCommand[1], _connection))
            {
                continue;
            }

            bool isDataCorrect = IncomingMessage.IsCheckCharacterCorrect(rawCommand);

            // Checked on the raw bytes: the first copy of the command has moved the message counter on, so
            // the second one cannot be decrypted. The reply is not encrypted again either, because the nonce
            // it was made with must not be used for anything else.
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
                Logger?.LogInformation("Received Command: {CommandType}",
                    Enum.GetName(typeof(CommandType), command.Type));
                Logger?.LogDebug("Incoming: {Data}", BitConverter.ToString(rawCommand));
            }

            if (!await HandleCommand(command, rawCommand).ConfigureAwait(false))
            {
                return command;
            }
        }
    }

    /// <summary>
    /// Sends a reply back to the ACU.
    /// </summary>
    /// <param name="reply">The reply to send.</param>
    /// <param name="sendUnsecured">Whether to send without security.</param>
    internal async Task SendReply(OutgoingReply reply, bool sendUnsecured = false)
    {
        if (reply.Command.Type == (byte)CommandType.KeySet && reply.Code == (byte)ReplyType.Ack)
        {
            HandleKeySetUpdate(reply);
        }

        var replyBuffer = reply.BuildMessage(sendUnsecured ? null : this);

        // Unlike in OSDP 2, that includes osdp_BUSY. An ACU that received it encrypts the command again, so
        // one that repeats the frame did not.
        _commandSequence.ReplySent(replyBuffer);

        await WriteReply(reply, replyBuffer).ConfigureAwait(false);
    }

    private Task WriteReply(OutgoingReply reply, byte[] replyBuffer)
    {
        if (reply.Command.Type != (byte)CommandType.Poll)
        {
            Logger?.LogInformation("Sending Reply: {Reply}",
                Enum.GetName(typeof(ReplyType), reply.PayloadData.Code));
            Logger?.LogDebug("Outgoing: {Data}", BitConverter.ToString(replyBuffer));
        }

        return WriteWhenLineIsIdle(replyBuffer);
    }

    /// <summary>
    /// The line must be seen idle for two character times before this PD may drive it (OSDP v2.2.2
    /// subclause 5.7), as in <see cref="PdMessageSecureChannel"/>.
    /// </summary>
    private async Task WriteWhenLineIsIdle(byte[] replyBuffer)
    {
        await LineTiming.WaitAsync(LineTiming.IdleLine(_connection.BaudRate), _commandReceivedTimestamp)
            .ConfigureAwait(false);

        await _connection.WriteAsync(replyBuffer).ConfigureAwait(false);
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

        if (IsSecurityEstablished && !command.IsValidMac)
        {
            // The message counters of the ACU and this PD are out of step, or the ACU did not send it
            Logger?.LogWarning("Received a command that does not authenticate");
            await RejectCommand(command, ErrorCode.CommunicationSecurityNotMet).ConfigureAwait(false);
            return true;
        }

        _commandSequence.CommandAccepted(rawCommand);

        var reply = (command.IsValidMac, (CommandType)command.Type) switch
        {
            (false, _) => HandleInvalidMac(),
            (true, CommandType.SessionChallenge) => HandleSessionChallenge(command),
            (true, CommandType.ServerCryptogram) => HandleSCrypt(command),
            _ => ValidateCommandSecurity(command)
        };

        if (reply == null) return false;

        await SendReply(new OutgoingReply(command, reply), reply.Code == (byte)ReplyType.Nak);

        // Only once the server cryptogram has been accepted. A rejected one leaves the handshake failed until
        // the ACU starts a new one (OSDP v2.2.2 Annex D.1.3.4).
        if (reply.Code == (byte)ReplyType.InitialRMac)
        {
            OSDP3Context.IsSecurityEstablished = true;
        }

        return true;
    }

    /// <summary>
    /// Answers a command that this PD does not process, because it is damaged, out of sequence or does not
    /// authenticate, with an unencrypted osdp_NAK (OSDP v2.2.2 Table 2, SQN and CKSUM/CRC_LSB).
    /// </summary>
    /// <remarks>
    /// In a secure channel session, the NAK is sent on SQN zero to end the session, and this PD drops its
    /// own so that both sides start a new one (Annex D.6). The NAK is not kept as the last reply. If the ACU
    /// goes on to repeat the last command that was processed, it still gets the reply to that command.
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

    private static PayloadData HandleInvalidMac()
    {
        return new Nak(ErrorCode.CommunicationSecurityNotMet);
    }

    /// <summary>
    /// Handles the OSDP 3 session challenge (osdp_CHLNG) from the ACU.
    /// </summary>
    /// <param name="command">The incoming session challenge command.</param>
    /// <returns>A ChallengeResponse reply.</returns>
    private PayloadData HandleSessionChallenge(IncomingMessage command)
    {
        // A new session, so it uses any key set by osdp_KEYSET during the one it replaces
        OSDP3Context.UpdateBaseKey(_securityKey);

        byte[] rndA = command.Payload;
        byte[] rndB = new byte[16];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(rndB);
        }

        OSDP3Context.DeriveSessionKeys(rndA, rndB);
        OSDP3Context.ClientUID = (byte[])_clientUID.Clone();

        var clientCryptogram = OSDP3Context.ComputeCryptogram(rndA, rndB);
        _expectedServerCryptogram = OSDP3Context.ComputeCryptogram(rndB, rndA);

        return new ChallengeResponse(_clientUID, rndB, clientCryptogram, false);
    }

    /// <summary>
    /// Handles the OSDP 3 server cryptogram (osdp_SCRYPT) from the ACU.
    /// </summary>
    /// <param name="command">The incoming server cryptogram command.</param>
    /// <returns>An InitialRMac reply (empty payload for OSDP 3).</returns>
    private PayloadData HandleSCrypt(IncomingMessage command)
    {
        var serverCryptogram = command.Payload;

        // Good for one attempt. The keys it goes with are gone once the session has ended, and accepting it
        // again would only establish a session that has none.
        var expectedServerCryptogram = _expectedServerCryptogram;
        _expectedServerCryptogram = null;

        if (command.SecurityBlockType != (byte)SecurityBlockType.SecureConnectionSequenceStep3OSDP3)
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
            // OSDP 3: no RMAC computation. Return empty RMAC and establish via counter/nonce.
            return new InitialRMac(Array.Empty<byte>(), true);
        }

        return new Nak(ErrorCode.DoesNotSupportSecurityBlock);
    }

    private PayloadData ValidateCommandSecurity(IncomingMessage command)
    {
        if (IsSecurityEstablished)
        {
            return command.IsSecureMessage ? null : new Nak(ErrorCode.CommunicationSecurityNotMet);
        }

        if (SecurityMode != SecurityMode.FullSecurity)
        {
            return null;
        }

        return Array.IndexOf(AllowUnsecured, (CommandType)command.Type) >= 0
            ? null
            : new Nak(ErrorCode.CommunicationSecurityNotMet);
    }

    /// <summary>
    /// Takes over a key that the device was given on another connection. Whoever is on this connection may only
    /// have the replaced key, so a session or handshake with it ends.
    /// </summary>
    private void UseKeySetOnAnotherConnection()
    {
        var deviceKey = GetDeviceKey?.Invoke();
        if (deviceKey == null || deviceKey.SequenceEqual(_securityKey)) return;

        Logger?.LogInformation("The key was changed on another connection, ending any session with the old one");
        ResetSecureChannelSession();
        _expectedServerCryptogram = null;
        _securityKey = deviceKey;
        if (IsSecurityRequired?.Invoke() == true) SecurityMode = SecurityMode.FullSecurity;
    }

    private void HandleKeySetUpdate(OutgoingReply reply)
    {
        var keySetPayload = EncryptionKeyConfiguration.ParseData(reply.Command.Payload);
        _securityKey = keySetPayload.KeyData;
    }
}
