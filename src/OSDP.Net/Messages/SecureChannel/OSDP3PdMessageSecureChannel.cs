using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OSDP.Net.Connections;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;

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
    // The key for the next session. osdp_KEYSET changes it without ending the current session.
    private byte[] _securityKey;
    private byte[] _expectedServerCryptogram;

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
    /// Reads the next command from the ACU, handling OSDP 3 handshake messages internally.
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
            var commandBuffer = new Collection<byte>();

            if (!await Bus.WaitForStartOfMessage(_connection, commandBuffer, TimeSpan.FromSeconds(8),
                    cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            if (!await Bus.WaitForMessageLength(_connection, commandBuffer, cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException("Timeout waiting for command message length");
            }

            ushort messageLength = Bus.ExtractMessageLength(commandBuffer);

            // A length too short to hold a header and check character can only come from line noise, so
            // resynchronize on the next SOM (OSDP v2.2.2 subclause 5.8)
            if (messageLength < IncomingMessage.MinimumMessageLength)
            {
                Logger?.LogDebug("Discarded a frame with a length of {Length}", messageLength);
                continue;
            }

            if (!await Bus.WaitForRestOfMessage(_connection, commandBuffer, messageLength, cancellationToken)
                    .ConfigureAwait(false))
            {
                throw new TimeoutException("Timeout waiting for command of reply message");
            }

            var rawCommand = commandBuffer.ToArray();

            // Checked before parsing, because parsing decrypts the frame and one encrypted for another PD
            // fails to authenticate with this PD's session key
            if (!PdMessageSecureChannel.IsAddressedTo(Address, rawCommand[1], _connection))
            {
                continue;
            }

            var command = new IncomingMessage(rawCommand.AsSpan(), this);

            if (command.Type != (byte)CommandType.Poll)
            {
                Logger?.LogInformation("Received Command: {CommandType}",
                    Enum.GetName(typeof(CommandType), command.Type));
                Logger?.LogDebug("Incoming: {Data}", BitConverter.ToString(rawCommand));
            }

            if (!await HandleCommand(command).ConfigureAwait(false))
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

        if (reply.Command.Type != (byte)CommandType.Poll)
        {
            Logger?.LogInformation("Sending Reply: {Reply}",
                Enum.GetName(typeof(ReplyType), reply.PayloadData.Code));
            Logger?.LogDebug("Outgoing: {Data}", BitConverter.ToString(replyBuffer));
        }

        await _connection.WriteAsync(replyBuffer);
    }

    private async Task<bool> HandleCommand(IncomingMessage command)
    {
        var reply = (command.IsValidMac, (CommandType)command.Type) switch
        {
            (false, _) => HandleInvalidMac(),
            (true, CommandType.SessionChallenge) => HandleSessionChallenge(command),
            (true, CommandType.ServerCryptogram) => HandleSCrypt(command),
            _ => ValidateCommandSecurity(command)
        };

        if (reply == null) return false;

        await SendReply(new OutgoingReply(command, reply), reply.Code == (byte)ReplyType.Nak);

        if (command.Type == (byte)CommandType.ServerCryptogram)
        {
            OSDP3Context.IsSecurityEstablished = true;
        }

        return true;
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

        if (command.SecurityBlockType != (byte)SecurityBlockType.SecureConnectionSequenceStep3OSDP3)
        {
            Logger?.LogWarning("Received unexpected security block type: {SecurityBlockType}",
                command.SecurityBlockType);
        }
        else if (!serverCryptogram.SequenceEqual(_expectedServerCryptogram))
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

        return AllowUnsecured.Contains((CommandType)command.Type)
            ? null
            : new Nak(ErrorCode.CommunicationSecurityNotMet);
    }

    private void HandleKeySetUpdate(OutgoingReply reply)
    {
        var keySetPayload = EncryptionKeyConfiguration.ParseData(reply.Command.Payload);
        _securityKey = keySetPayload.KeyData;
    }
}
